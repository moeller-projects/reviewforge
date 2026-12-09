using System.Collections.Immutable;
using System.Text;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed partial class FixCheckpointBoundaryTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "checkpoint-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _Run = Guid.NewGuid();
    private readonly PrKey _Pr = new("org", "project", "repo", 1);
    private readonly FakeFindingStore _Store = new();
    private readonly FakePullRequestSource _Source = new() { RetainPublicationEvidence = true };
    private readonly FakeGitOps _Git = new() { LocalHeadSha = "head-sha" };
    private readonly ScriptedChatClient _Chat;
    private bool _Held = true;
    private AutoFixCommitGranularity _Granularity = AutoFixCommitGranularity.Single;
    private readonly RepoCheckout _Checkout;
    public FixCheckpointBoundaryTests()
    {
        Directory.CreateDirectory(_Root);
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "old\r\n");
        File.WriteAllText(Path.Combine(_Root, "B.cs"), "other");
        _Checkout = new RepoCheckout(_Root, new Lease(), _Run, "repo");
        _Source.ChangedFiles = [new("A.cs", ChangedFileType.Edit), new("B.cs", ChangedFileType.Edit)];
        _Source.Threads = [new(42, "finding", ReviewThreadStatus.Active, [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("A.cs", 1, 1)),
            new(1, "competitor", ReviewThreadStatus.Active, [], new("B.cs", 1, 1))];
        _Chat = new ScriptedChatClient(Edit(), Done());
    }
    private sealed class Lease : IDisposable { public void Dispose() { } }
    public void Dispose() { _Checkout.Dispose(); Directory.Delete(_Root, true); }
    private FixCheckpointBoundary Boundary() => new(_Store, _Source, _Git,
        new NativeReviewAgent(new FakeChatClientFactory(_Chat)), new ContextStore());
    private static ChatResponse Edit(string path = "A.cs") => ScriptedChatClient.FunctionCalls(("EditFile",
        new Dictionary<string, object?> { ["path"] = path, ["edits"] = new[] { new LineEdit(null, null, 1, 1, "changed") } }));
    private static ChatResponse Done() => ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "fixed" }));
    private async Task Select(bool deterministic = false, AutoFixPublishMode mode = AutoFixPublishMode.Suggestion,
        params SelectedFixWork[] extra)
    {
        var item = deterministic ? new SelectedFixWork("finding", FixOrigin.Deterministic,
            new FixProposal("A.cs", 1, 1, "changed", "safe", FixOrigin.Deterministic), null, null)
            : new SelectedFixWork("command:42", FixOrigin.LlmCommanded, null,
                new FixCommand(42, new("A.cs", 1, 1), "do <only> this", "quote"), DateTimeOffset.UtcNow);
        var checkpoint = await _Store.CreateFixContinuationAsync(new(_Run, "head-sha",
            new(mode, _Granularity, "Bot", "bot@example.com", 2), [item, .. extra]) { Pr = _Pr }, TestContext.Current.CancellationToken);
        await Boundary().BindTargetAsync(_Pr, _Run, item.Key, 42, () => _Held, TestContext.Current.CancellationToken);
    }
    private Task<IReadOnlyList<PreparedCheckpointFix>> Prepare(RepoCheckout? checkout = null) =>
        Boundary().PrepareAsync(_Pr, _Run, checkout ?? _Checkout, () => _Held, TestContext.Current.CancellationToken);
    private Task Publish() => Boundary().PublishSuggestionsAsync(_Pr, _Run, () => _Held, TestContext.Current.CancellationToken);
    private Task<FixContinuation?> Read() => _Store.GetFixContinuationAsync(_Run, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false, AutoFixPublishMode.Suggestion)]
    [InlineData(true, AutoFixPublishMode.Suggestion)]
    [InlineData(false, AutoFixPublishMode.CommitOnHead)]
    [InlineData(true, AutoFixPublishMode.CommitOnHead)]
    public async Task Exact_preparation_supports_both_origins_and_modes(bool deterministic, AutoFixPublishMode mode)
    {
        await Select(deterministic, mode);
        var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("old\r\n")).ToArray();
        File.WriteAllBytes(Path.Combine(_Root, "A.cs"), original);
        var prepared = Assert.Single(await Prepare());
        Assert.Equal("A.cs", prepared.Change.FilePath);
        Assert.Equal("changed", prepared.Change.Replacement);
        Assert.Equal(deterministic ? 0 : 2, _Chat.Calls);
        if (!deterministic)
            Assert.Contains(_Chat.Received[0], message => message.Text.Contains("do &lt;only&gt; this", StringComparison.Ordinal)
                && message.Text.Contains("quote", StringComparison.Ordinal));
        Assert.Equal("other", File.ReadAllText(Path.Combine(_Root, "B.cs")));
        if (mode == AutoFixPublishMode.Suggestion) Assert.Equal(original, File.ReadAllBytes(Path.Combine(_Root, "A.cs")));
        else { Assert.Contains("changed", File.ReadAllText(Path.Combine(_Root, "A.cs"))); Assert.NotNull(prepared.Editor.GetSessionChange("A.cs")); prepared.Editor.RevertFile("A.cs"); Assert.Equal(original, File.ReadAllBytes(Path.Combine(_Root, "A.cs"))); }
        Assert.Empty(_Source.PostedSuggestions);
    }

    [Fact]
    public async Task Fresh_bound_selection_survives_recovery_and_still_prepares_and_commits()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var before = (await Read())!;
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.Equal(before, await Read());
        Assert.Empty(_Source.Replies);
        var prepared = await Prepare();
        await Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken);
        Assert.Single(_Git.Commits);
        Assert.Single(_Git.Pushes);
        Assert.True((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData("before-save")]
    [InlineData("saved-disconnected")]
    [InlineData("bytes")]
    [InlineData("head")]
    [InlineData("claim")]
    public async Task Commit_preparing_is_durable_before_commit_and_rechecks_after_phase_write(string failure)
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        if (failure == "before-save") _Store.ThrowOnFixContinuationWrite = true;
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            Assert.Empty(_Git.Commits);
            Assert.Equal(FixContinuationStatus.CommitPreparing, checkpoint.Progress[0].Status);
            if (failure == "saved-disconnected") throw new IOException("phase response lost");
            if (failure == "bytes") File.AppendAllText(Path.Combine(_Root, "A.cs"), "foreign");
            if (failure == "head") _Git.LocalHeadSha = "foreign";
            if (failure == "claim") _Held = false;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        Assert.Empty(_Git.Commits);
        Assert.Empty(_Git.Pushes);
        _Store.ThrowOnFixContinuationWrite = false;
        _Store.AfterFixContinuationAdvance = null;
        _Held = true;
        if (failure != "before-save")
            await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        if (failure == "before-save")
        {
            Assert.Equal(FixContinuationStatus.Selected, (await Read())!.Progress[0].Status);
            Assert.Empty(_Source.Replies);
            await Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken);
            Assert.Single(_Git.Commits);
        }
        else
        {
            Assert.True((await Read())!.IsComplete);
            Assert.Contains("not attempted", Assert.Single(_Source.Replies).Text);
        }
    }

    [Fact]
    public async Task Partial_group_preparing_writes_never_commit_and_recover_all_original_bindings()
    {
        var second = new SelectedFixWork("second", FixOrigin.Deterministic,
            new("B.cs", 1, 1, "updated", "safe"), null, null);
        _Source.Threads[1] = new(1, "second", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("B.cs", 1, 1));
        await Select(true, AutoFixPublishMode.CommitOnHead, second);
        await Boundary().BindTargetAsync(_Pr, _Run, "second", 1, () => _Held, TestContext.Current.CancellationToken);
        var prepared = await Prepare();
        _Store.AfterFixContinuationAdvance = _ => _Store.ThrowOnFixContinuationWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        Assert.Empty(_Git.Commits);
        var partial = (await Read())!;
        Assert.Equal(FixContinuationStatus.CommitPreparing, partial.Progress[0].Status);
        Assert.Equal(FixContinuationStatus.Selected, partial.Progress[1].Status);
        _Store.AfterFixContinuationAdvance = null;
        _Store.ThrowOnFixContinuationWrite = false;
        _Store.ThrowOnPushedFixRead = true;
        await Assert.ThrowsAsync<IOException>(() => Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken));
        Assert.Equal(partial, await Read());
        _Store.ThrowOnPushedFixRead = false;
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.Equal(new int?[] { 42, 1 }, (await Read())!.Progress.Select(progress => progress.ThreadId).ToArray());
        Assert.Equal(2, _Source.Replies.Count);
        Assert.All(_Source.Replies, reply => Assert.Contains("not attempted", reply.Text));
        Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Commit_consumer_persists_intent_and_recovers_reply_without_prepared_editors(bool deterministic)
    {
        await Select(deterministic, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        _Source.AfterReply = (_, _) => throw new IOException("reply response lost");
        await Assert.ThrowsAsync<IOException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        Assert.True(Assert.Single(_Store.PushedFixes).Pushed);
        Assert.Single(_Git.Pushes);
        _Source.AfterReply = null;
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.Single(_Source.Replies);
        Assert.Single(_Git.Commits);
        Assert.True((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData(true, "checkpoint")]
    [InlineData(false, "checkpoint")]
    [InlineData(true, "commit")]
    [InlineData(false, "canonical")]
    [InlineData(true, "first-write")]
    [InlineData(false, "before-canonical")]
    public async Task Prepush_partial_batch_recovers_with_truthful_failure_reply(bool deterministic, string failure)
    {
        _Granularity = AutoFixCommitGranularity.PerFix;
        var second = new SelectedFixWork("second", FixOrigin.Deterministic,
            new("B.cs", 1, 1, "updated", "safe", FixOrigin.Deterministic), null, null);
        _Source.Threads = [_Source.Threads[0], new(1, "second", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("B.cs", 1, 1))];
        await Select(deterministic, AutoFixPublishMode.CommitOnHead, second);
        await Boundary().BindTargetAsync(_Pr, _Run, "second", 1, () => _Held, TestContext.Current.CancellationToken);
        var prepared = await Prepare();
        if (failure == "checkpoint") _Git.AfterCommit = () => _Store.ThrowOnFixContinuationWrite = true;
        if (failure == "first-write") _Store.AfterFixContinuationAdvance = _ => _Store.ThrowOnFixContinuationWrite = true;
        if (failure == "before-canonical") _Store.ThrowOnPushedFixSave = true;
        if (failure == "commit") _Git.AfterCommit = () => _Git.ThrowOnCommit = new IOException("second commit failed");
        if (failure == "canonical") _Store.AfterSavePushedIntent = () => throw new IOException("canonical response lost");
        await Assert.ThrowsAnyAsync<Exception>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        _Store.ThrowOnFixContinuationWrite = false;
        _Store.AfterFixContinuationAdvance = null;
        _Store.AfterSavePushedIntent = null;
        // A canonical save that succeeded is ambiguous, not proof of no push attempt.
        if (failure == "canonical")
        {
            await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
            Assert.False((await Read())!.IsComplete);
        }
        else
        {
            await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
            Assert.True((await Read())!.IsComplete);
            Assert.All(_Source.Replies, reply => Assert.Contains("not attempted", reply.Text));
            Assert.Equal(2, _Source.Replies.Count);
        }
        Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(AutoFixCommitGranularity.Single, false)]
    [InlineData(AutoFixCommitGranularity.PerFix, false)]
    [InlineData(AutoFixCommitGranularity.PerFix, true)]
    public async Task Commit_policy_coalesces_same_file_and_stages_only_selected_paths(AutoFixCommitGranularity granularity, bool ambiguous)
    {
        _Granularity = granularity;
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "old\nmiddle\nold\n");
        var a = new SelectedFixWork("a2", FixOrigin.Deterministic, new("A.cs", 3, 3, "a2", "safe"), null, null);
        var b = new SelectedFixWork("b", FixOrigin.Deterministic, new("B.cs", 1, 1, "b", "safe"), null, null);
        _Source.Threads.Add(new(43, "a2", ReviewThreadStatus.Active, [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("A.cs", 3, 3)));
        _Source.Threads.Add(new(44, "b", ReviewThreadStatus.Active, [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("B.cs", 1, 1)));
        await Select(true, AutoFixPublishMode.CommitOnHead, a, b);
        await Boundary().BindTargetAsync(_Pr, _Run, "a2", 43, () => _Held, TestContext.Current.CancellationToken);
        await Boundary().BindTargetAsync(_Pr, _Run, "b", 44, () => _Held, TestContext.Current.CancellationToken);
        var prepared = await Prepare();
        if (ambiguous)
        {
            _Git.AfterPush = () => throw new IOException("accepted then disconnected");
            await Assert.ThrowsAsync<IOException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
            _Git.RemoteTip = "descendant";
            _Git.RemoteBranchCommits.Add(_Store.PushedFixes[^1].CommitSha);
            await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
            Assert.Empty(_Source.Replies);
            Assert.False((await Read())!.IsComplete);
            foreach (var row in _Store.PushedFixes) _Git.RemoteBranchCommits.Add(row.CommitSha);
            await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        }
        else await Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken);
        Assert.Equal(granularity == AutoFixCommitGranularity.Single ? 1 : 2, _Git.Commits.Count);
        Assert.Equal(3, _Store.PushedFixes.Count);
        Assert.All(_Git.Commits, commit => Assert.NotNull(commit.Paths));
        Assert.Equal(new[] { "A.cs", "B.cs" }, _Git.Commits.SelectMany(commit => commit.Paths!).Order().ToArray());
        Assert.All(_Git.CommitAuthors, author => Assert.Equal(("Bot", "bot@example.com"), author));
        Assert.True((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData("pre-read")]
    [InlineData("cas")]
    [InlineData("ambiguous")]
    public async Task Commit_recovery_distinguishes_definite_refusal_from_unknown_transport(string failure)
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        if (failure == "pre-read") _Git.RemoteTip = "moved";
        if (failure == "cas") _Git.ThrowOnPush = new ReviewForge.Core.Pipeline.PrHeadChangedException("head-sha", "moved");
        if (failure == "ambiguous") _Git.AfterPush = () => throw new IOException("accepted then disconnected");
        await Assert.ThrowsAnyAsync<Exception>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        var pending = (await Read())!;
        if (failure != "ambiguous")
        {
            Assert.Equal(FixContinuationStatus.PushRejected, pending.Progress[0].Status);
            Assert.Empty(_Store.PushedFixes);
            _Source.AfterReply = (_, _) => throw new IOException("lost failure reply response");
            await Assert.ThrowsAsync<IOException>(() => Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken));
            _Source.AfterReply = null;
        }
        else
        {
            Assert.Equal(FixContinuationStatus.PushPending, pending.Progress[0].Status);
            _Git.RemoteTip = "later-descendant";
            await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
            Assert.Empty(_Source.Replies);
            Assert.False((await Read())!.IsComplete);
            _Git.RemoteBranchCommits.Add(Assert.Single(_Store.PushedFixes).CommitSha);
        }
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.Single(_Source.Replies);
        Assert.Single(_Git.Commits);
        Assert.Equal(failure == "ambiguous" ? 1 : 0, _Git.Pushes.Count);
    }

    [Theory]
    [InlineData("local")]
    [InlineData("bytes")]
    [InlineData("bytes-during-head-read")]
    [InlineData("claim-after-intent")]
    [InlineData("claim-after-tip")]
    [InlineData("local-after-tip")]
    public async Task Commit_rejects_drift_and_lost_ownership_without_push(string failure)
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        if (failure == "local") _Git.LocalHeadSha = "foreign";
        if (failure == "bytes") File.AppendAllText(Path.Combine(_Root, "A.cs"), "foreign");
        if (failure == "bytes-during-head-read")
        {
            var reads = 0;
            _Git.BeforeLocalHead = () => { if (++reads == 2) File.AppendAllText(Path.Combine(_Root, "A.cs"), "foreign"); };
        }
        if (failure == "claim-after-intent") _Store.AfterSavePushedIntent = () => _Held = false;
        if (failure == "claim-after-tip") _Git.BeforeRemoteTip = () => _Held = false;
        if (failure == "local-after-tip") _Git.BeforeRemoteTip = () => _Git.LocalHeadSha = "foreign";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        Assert.Empty(_Git.Pushes);
        Assert.Empty(_Source.Replies);
    }

    [Fact]
    public async Task Commit_intent_is_canonical_before_push_and_confirmation_precedes_reply()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        _Git.AfterCommit = () => Assert.Equal(FixContinuationStatus.CommitPreparing,
            Read().GetAwaiter().GetResult()!.Progress[0].Status);
        _Git.BeforePush = () =>
        {
            Assert.False(Assert.Single(_Store.PushedFixes).Pushed);
            Assert.Equal(FixContinuationStatus.PushPending, Read().GetAwaiter().GetResult()!.Progress[0].Status);
            Assert.Empty(_Source.Replies);
        };
        _Source.AfterReply = (_, _) => Assert.True(Assert.Single(_Store.PushedFixes).Pushed);
        await Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.Contains("bot@example.com", (await Read())!.Selection.Policy.CommitAuthorEmail);
        Assert.DoesNotContain("AI-Drafted", Assert.Single(_Git.Commits).Message);
    }

    [Fact]
    public async Task Already_replied_canonical_record_completes_checkpoint_without_a_second_host_write()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        _Source.AfterReply = (_, _) => throw new IOException("response lost");
        await Assert.ThrowsAsync<IOException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        var row = Assert.Single(_Store.PushedFixes);
        await _Store.MarkPushedFixRepliedAsync(row.Id, TestContext.Current.CancellationToken);
        _Source.Threads.Clear();
        _Source.AfterReply = null;
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.Single(_Source.Replies);
    }

    [Fact]
    public async Task Revision_race_after_commit_never_pushes_or_retargets()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        _Git.AfterCommit = () =>
        {
            var latest = Read().GetAwaiter().GetResult()!;
            _Store.AdvanceFixContinuationAsync(_Run, latest.Revision, "finding", latest.Progress[0], TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        Assert.Empty(_Git.Pushes);
        Assert.Empty(_Store.PushedFixes);
        Assert.Equal(42, (await Read())!.Progress[0].ThreadId);
    }

    [Fact]
    public async Task Commit_reply_recovery_requires_full_current_bot_body_and_target_evidence()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = await Prepare();
        _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("response lost");
        await Assert.ThrowsAsync<IOException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout, prepared, () => _Held, TestContext.Current.CancellationToken));
        _Source.AfterReply = null;
        var progress = (await Read())!.Progress[0];
        var target = _Source.Threads.Single(thread => thread.Id == 42);
        _Source.Threads.Remove(target);
        _Source.Threads.Add(target with { Comments = [.. target.Comments,
            new("other-bot", "other", true, progress.Publication!.Body, DateTimeOffset.UtcNow)] });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken));
        Assert.False((await Read())!.IsComplete);
        target = _Source.Threads.Single(thread => thread.Id == 42);
        _Source.Threads.Remove(target);
        _Source.Threads.Add(target with { Comments = [.. target.Comments,
            new(_Source.User.Id, "bot", true, progress.Publication.Body, DateTimeOffset.UtcNow)] });
        await Boundary().RecoverCommitsAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.True((await Read())!.IsComplete);
        Assert.Single(_Source.Replies);
    }

    [Fact]
    public async Task Forged_prepared_result_cannot_commit()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var prepared = Assert.Single(await Prepare());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().CommitAsync(_Pr, _Run, _Checkout,
            [prepared with { Change = prepared.Change with { FilePath = "B.cs" } }], () => _Held, TestContext.Current.CancellationToken));
        Assert.Empty(_Git.Commits);
    }

    [Fact]
    public async Task Suggestion_intent_precedes_post_and_reconciles_after_disconnect_without_editors()
    {
        await Select(true);
        await Prepare();
        _Source.AfterSuggestionPost = () =>
        {
            Assert.Equal(FixContinuationStatus.PublicationReady, Read().GetAwaiter().GetResult()!.Progress[0].Status);
            throw new IOException("lost response");
        };
        await Assert.ThrowsAsync<IOException>(Publish);
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        _Source.AfterSuggestionPost = null;
        await Publish();
        Assert.Single(_Source.PostedSuggestions);
        Assert.Single(_Source.Replies);
        Assert.Equal(42, _Source.Replies[0].ThreadId);
        Assert.True((await Read())!.IsComplete);
        Assert.Empty(_Source.StatusChanges);
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Reply_disconnect_reconciles_without_duplicate_reply_or_post()
    {
        await Select(); await Prepare();
        _Source.AfterReply = (_, _) => throw new IOException("reply response lost");
        await Assert.ThrowsAsync<IOException>(Publish);
        _Source.AfterReply = null;
        await Publish();
        Assert.Single(_Source.Replies); Assert.Single(_Source.PostedSuggestions);
        Assert.True((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData("human", false)]
    [InlineData("other-bot", true)]
    public async Task Forged_marker_is_not_safe_evidence(string author, bool bot)
    {
        await Select(true); await Prepare();
        var saved = (await Read())!.Progress[0].Publication!;
        _Source.Threads.Add(new(500, null, ReviewThreadStatus.Active,
            [new(author, author, bot, saved.Body, DateTimeOffset.UtcNow)], saved.Anchor));
        await Publish();
        Assert.Single(_Source.PostedSuggestions);
        Assert.True((await Read())!.IsComplete);
    }

    [Fact]
    public async Task Ambiguous_absent_suggestion_is_not_blindly_reposted()
    {
        await Select(true); await Prepare();
        _Source.AfterSuggestionPost = () => throw new IOException("lost response");
        await Assert.ThrowsAsync<IOException>(Publish);
        _Source.Threads.RemoveAll(t => t.Id >= 1000);
        _Source.AfterSuggestionPost = null;
        await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Single(_Source.PostedSuggestions);
        Assert.False((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Lease_or_head_loss_after_post_prevents_reply(bool loseLease)
    {
        await Select(); await Prepare();
        _Source.AfterSuggestionPost = () => { if (loseLease) _Held = false; else _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" }; };
        await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Empty(_Source.Replies);
        Assert.False((await Read())!.IsComplete);
    }

    [Theory]
    [InlineData("pooled")]
    [InlineData("run")]
    [InlineData("repo")]
    [InlineData("head")]
    [InlineData("lease")]
    [InlineData("remote")]
    public async Task Preparation_rejects_unsafe_boundary_before_provider(string failure)
    {
        await Select();
        using var checkout = new RepoCheckout(_Root, new Lease(), failure == "pooled" ? null : failure == "run" ? Guid.NewGuid() : _Run,
            failure == "repo" ? "wrong" : "repo");
        if (failure == "head") _Git.LocalHeadSha = "moved";
        if (failure == "lease") _Held = false;
        if (failure == "remote") _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare(checkout));
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Exact_target_binding_cannot_substitute_competing_thread()
    {
        await Select();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().BindTargetAsync(_Pr, _Run, "command:42", 1, () => true, TestContext.Current.CancellationToken));
        Assert.Equal(42, (await Read())!.Progress[0].ThreadId);
    }

    private async Task SelectBatch(AutoFixPublishMode mode, params SelectedFixWork[] items)
    {
        await _Store.CreateFixContinuationAsync(new(_Run, "head-sha",
            new(mode, AutoFixCommitGranularity.Single, "Bot", "bot@example.com", 2), [.. items]) { Pr = _Pr }, TestContext.Current.CancellationToken);
        for (var i = 0; i < items.Length; i++)
        {
            var item = items[i];
            var anchor = item.Command?.Anchor ?? new(item.Proposal!.FilePath, item.Proposal.StartLine, item.Proposal.EndLine);
            var id = item.Command?.ThreadId ?? 42 + i;
            _Source.Threads.RemoveAll(t => t.Id == id);
            _Source.Threads.Add(new(id, item.Proposal is null ? null : item.Key, ReviewThreadStatus.Active,
                [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], anchor));
            await Boundary().BindTargetAsync(_Pr, _Run, item.Key, id, () => _Held, TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Same_file_deterministic_growth_and_shrink_keep_original_coordinates(bool shrink, bool repeated)
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), repeated ? "a\nc\nc\n" : "a\nb\nc\n");
        await SelectBatch(AutoFixPublishMode.CommitOnHead,
            new("first", FixOrigin.Deterministic, new("A.cs", 1, shrink ? 2 : 1, shrink ? "x" : "x\ny", "safe"), null, null),
            new("last", FixOrigin.Deterministic, new("A.cs", 3, 3, "z", "safe"), null, null));

        var fixes = await Prepare();
        Assert.Equal(2, fixes.Count);
        Assert.Equal(shrink ? "x\nz\n" : $"x\ny\n{(repeated ? "c" : "b")}\nz\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(3, fixes[1].Change.StartLine);
        foreach (var fix in fixes.Reverse()) fix.Editor.RevertFile(fix.Change.FilePath);
        Assert.Equal(repeated ? "a\nc\nc\n" : "a\nb\nc\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Command_coordinates_translate_after_deterministic_growth_or_shrink(bool shrink)
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "a\nc\nc\n");
        await SelectBatch(AutoFixPublishMode.CommitOnHead,
            new("first", FixOrigin.Deterministic, new("A.cs", 1, shrink ? 2 : 1, shrink ? "x" : "x\ny", "safe"), null, null),
            new("command:43", FixOrigin.LlmCommanded, null, new(43, new("A.cs", 3, 3), null, "quote"), DateTimeOffset.UtcNow));
        var line = shrink ? 2 : 4;
        var edit = ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        { ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(null, null, line, line, "z") } }));
        var chat = new ScriptedChatClient(edit, Done());
        var boundary = new FixCheckpointBoundary(_Store, _Source, _Git, new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());

        var fixes = await boundary.PrepareAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.Equal(shrink ? "x\nz\n" : "x\ny\nc\nz\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(3, fixes[1].Change.StartLine);
        Assert.Contains(chat.Received[0], message => message.Text.Contains($"lines {line}–{line}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Commands_before_and_after_a_length_changing_fix_keep_pinned_coordinates()
    {
        const string original = "a\nb\nc\nd\ne\n";
        File.WriteAllText(Path.Combine(_Root, "A.cs"), original);
        await SelectBatch(AutoFixPublishMode.CommitOnHead,
            new("middle", FixOrigin.Deterministic, new("A.cs", 3, 3, "c1\nc2", "safe"), null, null),
            new("command:43", FixOrigin.LlmCommanded, null, new(43, new("A.cs", 1, 1), null, "first"), DateTimeOffset.UtcNow),
            new("command:44", FixOrigin.LlmCommanded, null, new(44, new("A.cs", 5, 5), null, "last"), DateTimeOffset.UtcNow));
        ChatResponse EditAt(int line, string text) => ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        { ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(null, null, line, line, text) } }));
        var chat = new ScriptedChatClient(EditAt(1, "a1\na2"), Done(), EditAt(7, "z"), Done());
        var boundary = new FixCheckpointBoundary(_Store, _Source, _Git, new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());

        var fixes = await boundary.PrepareAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken);
        Assert.Equal("a1\na2\nb\nc1\nc2\nd\nz\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(new[] { 3, 1, 5 }, fixes.Select(fix => fix.Change.StartLine));
        foreach (var fix in fixes.Reverse()) fix.Editor.RevertFile(fix.Change.FilePath);
        Assert.Equal(original, File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Fact]
    public async Task Retrying_overlapping_suggestions_cannot_bypass_complete_selection_validation()
    {
        await SelectBatch(AutoFixPublishMode.Suggestion,
            new("first", FixOrigin.Deterministic, new("A.cs", 1, 1, "first", "safe"), null, null),
            new("second", FixOrigin.Deterministic, new("A.cs", 1, 1, "second", "safe"), null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().PrepareAsync(_Pr, _Run, _Checkout, () => _Held, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Fact]
    public async Task Persisted_command_output_cannot_overlap_another_selected_fix_on_reopen()
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "a\nb\nc\n");
        await SelectBatch(AutoFixPublishMode.Suggestion,
            new("first", FixOrigin.Deterministic, new("A.cs", 1, 1, "first", "safe"), null, null),
            new("command:43", FixOrigin.LlmCommanded, null, new(43, new("A.cs", 3, 3), null, "quote"), DateTimeOffset.UtcNow));
        var saved = (await Read())!;
        await _Store.AdvanceFixContinuationAsync(_Run, saved.Revision, "command:43",
            saved.Progress[1] with { Status = FixContinuationStatus.PublicationReady,
                Publication = new("saved command output", new("A.cs", 1, 1), "command:43") }, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Equal(FixContinuationStatus.Selected, (await Read())!.Progress[0].Status);
    }

    [Fact]
    public async Task Overlapping_deterministic_materialization_fails_and_rolls_back_accepted_commit_edits()
    {
        var second = new SelectedFixWork("finding-2", FixOrigin.Deterministic,
            new FixProposal("A.cs", 1, 1, "another", "safe"), null, null);
        _Source.Threads.Add(new(43, "finding-2", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("A.cs", 1, 1)));
        await Select(true, AutoFixPublishMode.CommitOnHead, second);
        await Boundary().BindTargetAsync(_Pr, _Run, second.Key, 43, () => true, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Deterministic_first_overlap_suppresses_command_without_model()
    {
        var command = new SelectedFixWork("command:42", FixOrigin.LlmCommanded, null,
            new FixCommand(42, new("A.cs", 1, 1), null, "quote"), DateTimeOffset.UtcNow);
        await Select(true, AutoFixPublishMode.CommitOnHead, command);
        await Boundary().BindTargetAsync(_Pr, _Run, command.Key, 42, () => true, TestContext.Current.CancellationToken);
        Assert.Single(await Prepare());
        Assert.Equal(0, _Chat.Calls);
        Assert.Equal(FixContinuationStatus.Skipped, (await Read())!.Progress[1].Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Partial_AutoFix_suggestion_is_accepted_but_commit_is_declined(bool suggestion)
    {
        await Select(false, suggestion ? AutoFixPublishMode.Suggestion : AutoFixPublishMode.CommitOnHead);
        // Replace the scripted TaskDone with an unfinished second turn.
        var chat = new ScriptedChatClient(Edit(), ScriptedChatClient.Text("still working"));
        var boundary = new FixCheckpointBoundary(_Store, _Source, _Git, new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
        var result = await boundary.PrepareAsync(_Pr, _Run, _Checkout, () => true, TestContext.Current.CancellationToken);
        Assert.Equal(suggestion ? 1 : 0, result.Count);
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(suggestion ? FixContinuationStatus.PublicationReady : FixContinuationStatus.Skipped, (await Read())!.Progress[0].Status);
    }

    [Fact]
    public async Task Commanded_deletion_preserves_legacy_valid_suggestion_anchor()
    {
        await Select();
        var deletion = ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        { ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(null, null, 1, 1, "") } }));
        var boundary = new FixCheckpointBoundary(_Store, _Source, _Git,
            new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(deletion, Done()))), new ContextStore());
        var prepared = Assert.Single(await boundary.PrepareAsync(_Pr, _Run, _Checkout, () => true, TestContext.Current.CancellationToken));
        Assert.Equal(1, prepared.Change.EndLine);
        Assert.Equal("", prepared.Change.Replacement);
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        await Publish();
        Assert.Equal(new ThreadAnchor("A.cs", 1, 1), Assert.Single(_Source.PostedSuggestions).Anchor);
    }

    [Theory]
    [InlineData("old")]
    [InlineData("old\n")]
    public async Task Deterministic_suggestion_restores_no_final_newline_and_LF(string original)
    {
        await Select(true);
        File.WriteAllText(Path.Combine(_Root, "A.cs"), original);
        Assert.Single(await Prepare());
        Assert.Equal(original, File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_error_or_cancellation_restores_at_checkpoint_boundary(bool cancel)
    {
        await Select(false, AutoFixPublishMode.CommitOnHead);
        using var cts = new CancellationTokenSource();
        _Chat.ThrowOnResponseAfterCalls = 1;
        _Chat.ThrowOnResponse = cancel ? new OperationCanceledException(cts.Token) : new IOException("provider failed");
        if (cancel) _Chat.CancelOnResponseFailure = cts;
        await Assert.ThrowsAnyAsync<Exception>(() => Boundary().PrepareAsync(_Pr, _Run, _Checkout, () => true, cts.Token));
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(FixContinuationStatus.Selected, (await Read())!.Progress[0].Status);
    }

    [Fact]
    public async Task Edit_tools_cannot_write_competing_eligible_file()
    {
        await Select();
        var chat = new ScriptedChatClient(Edit("B.cs"), Done());
        var boundary = new FixCheckpointBoundary(_Store, _Source, _Git, new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
        Assert.Empty(await boundary.PrepareAsync(_Pr, _Run, _Checkout, () => true, TestContext.Current.CancellationToken));
        Assert.Equal("other", File.ReadAllText(Path.Combine(_Root, "B.cs")));
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Fact]
    public async Task Deterministic_drift_is_not_reproposed_or_silently_materialized()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        var reads = 0;
        _Source.BeforeGetPullRequest = () => { if (++reads == 2) File.WriteAllText(Path.Combine(_Root, "A.cs"), "drift"); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal("drift", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal(0, _Chat.Calls);
        Assert.Equal(FixContinuationStatus.Selected, (await Read())!.Progress[0].Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Checkpoint_write_failure_never_reaches_host_and_restores_suggestion_bytes(bool duringPreparation)
    {
        await Select(true);
        if (!duringPreparation) await Prepare();
        _Store.ThrowOnFixContinuationWrite = true;
        if (duringPreparation) await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        else await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Empty(_Source.Replies);
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Fact]
    public async Task Unavailable_host_evidence_leaves_pending_without_reposting()
    {
        await Select(true); await Prepare();
        _Source.ThrowOnGetThreads = new IOException("host unavailable");
        await Assert.ThrowsAsync<IOException>(Publish);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Equal(FixContinuationStatus.PublicationReady, (await Read())!.Progress[0].Status);
    }

    [Theory]
    [InlineData("anchor")]
    [InlineData("body")]
    public async Task Own_bot_marker_on_different_anchor_or_body_is_not_evidence(string mismatch)
    {
        await Select(true); await Prepare();
        var intent = (await Read())!.Progress[0].Publication!;
        _Source.Threads.Add(new(700, null, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, mismatch == "body" ? intent.Body + "altered" : intent.Body, DateTimeOffset.UtcNow)],
            mismatch == "anchor" ? new("B.cs", 1, 1) : intent.Anchor));
        await Publish();
        Assert.Single(_Source.PostedSuggestions);
    }

    [Fact]
    public async Task Human_finding_thread_with_later_bot_reply_is_not_a_deterministic_target()
    {
        await Select(true);
        _Source.Threads[0] = _Source.Threads[0] with { Comments =
            [new("human", "human", false, "forged finding", DateTimeOffset.UtcNow),
             new(_Source.User.Id, "bot", true, "unrelated reply", DateTimeOffset.UtcNow)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Wrong_PR_or_unknown_item_cannot_consume_checkpoint()
    {
        await Select();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().PublishSuggestionsAsync(_Pr with { RepositoryId = "other" }, _Run, () => true, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary().BindTargetAsync(_Pr, _Run, "unselected", 42, () => true, TestContext.Current.CancellationToken));
        Assert.Empty(_Source.PostedSuggestions);
    }

    [Fact]
    public async Task Manifest_and_disposed_checkout_are_enforced()
    {
        await Select();
        _Source.ChangedFiles.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        _Checkout.Dispose();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Checkout_lease_ending_during_awaited_preflight_prevents_model()
    {
        await Select();
        var reads = 0;
        _Source.BeforeGetPullRequest = () => { if (++reads == 2) _Checkout.Dispose(); };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Commit_checkpoints_do_not_fall_back_to_suggestion_publication()
    {
        await Select(true, AutoFixPublishMode.CommitOnHead);
        await Assert.ThrowsAsync<InvalidOperationException>(Publish);
        Assert.Empty(_Source.PostedSuggestions);
    }

    [Fact]
    public async Task Provider_failure_and_post_provider_guard_loss_restore_commit_bytes()
    {
        await Select(false, AutoFixPublishMode.CommitOnHead);
        _Chat.BeforeResponse = calls => { if (calls == 1) _Held = false; };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Prepare());
        Assert.Equal("old\r\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }
}

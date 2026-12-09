using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ReviewFixRoutingTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "routing-core-" + Guid.NewGuid().ToString("N"));
    private readonly FakePullRequestSource _Source = new() { RetainPublicationEvidence = true };
    private readonly FakeFindingStore _Store = new();
    private readonly FakeGitOps _Git = new() { LocalHeadSha = "head-sha" };
    private static readonly PrKey Key = new("o", "p", "r", 1);
    private const string Rule = "fixture.rule";
    private readonly NativeReviewAgent _Agent;
    private readonly ScriptedChatClient _Chat;
    private readonly RepoCheckoutPool _Pool;

    public ReviewFixRoutingTests()
    {
        Directory.CreateDirectory(_Root);
        File.WriteAllText(Path.Combine(_Root, "a.cs"), "old\n");
        _Source.ChangedFiles = [new("a.cs", ChangedFileType.Edit)];
        _Git.AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n");
        _Chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "a.cs",
                ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = HashLine.Of("old"), ["replacement"] = "new" } } })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Changed old." })));
        _Agent = new(new FakeChatClientFactory(_Chat));
        _Pool = new(_Git, new FakeWorkspaceFs(), Path.Combine(_Root, "work"));
    }
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(FindingLikelihood.Unknown)]
    [InlineData(FindingLikelihood.Expected)]
    [InlineData(FindingLikelihood.Plausible)]
    [InlineData(FindingLikelihood.Theoretical)]
    public async Task Likelihood_does_not_change_automatic_fix_eligibility(FindingLikelihood likelihood)
    {
        using var ctx = Context(false);
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings = [ctx.Validation.AcceptedFindings[0] with { Likelihood = likelihood }],
        };
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Single(ctx.FixContinuation!.Selection.Items);
        await Source(ctx);
        await Continue(ctx);
        Assert.Single(_Source.PostedSuggestions);
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(_Root, "a.cs")));
    }

    private AutoFixOptions Options(AutoFixPublishMode mode = AutoFixPublishMode.Suggestion,
        bool enabled = true, string[]? authors = null, string[]? rules = null) => new()
    {
        Enabled = enabled, AllowedAuthors = authors ?? [_Source.Pr.CreatorId], AllowedRuleIds = rules ?? [Rule], EnableThreadFixCommands = true,
        PublishMode = mode, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test", MaxFixesPerRun = 1,
    };
    private SelectReviewFixesStage Selector(AutoFixOptions options) => new(new FindingFixerRegistry(
        [new StubFixer(Rule, new Dictionary<string, string> { ["old"] = "new" })]), options, _Store);
    private ReviewContext Context(bool command, Guid? id = null)
    {
        if (command) _Source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(_Source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var findings = command ? Array.Empty<RichFinding>() : new[] { new RichFinding { DedupeKey = "key", RuleId = Rule,
            Title = "Defect", Severity = "medium", Description = "Repair old", Category = "bug", Anchor = new("a.cs", 1, 1) } };
        return new(Key, DateTimeOffset.UtcNow, id)
        {
            PublishGuard = () => true,
            Fetch = new() { PullRequest = _Source.Pr, CurrentUser = _Source.User, Threads = _Source.Threads.ToArray(),
                ChangedFileManifest = _Source.ChangedFiles },
            Repository = new() { RepoDir = _Root, Diff = DiffIndex.Parse("+++ b/a.cs\n@@ -1 +1 @@\n+old\n") },
            Validation = new() { AcceptedFindings = findings },
            Reasoning = new() { Result = new() { Narrative = new() { ReviewSummary = "Reviewed" }, Findings = findings, Uncertainties = [] } },
        };
    }
    private async Task Publish(ReviewContext ctx)
    {
        await new PersistRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PublishFindingsStage(_Source, _Store, NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
    }
    private async Task Source(ReviewContext ctx)
    {
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new TriageThreadsStage(_Source, NullLogger<TriageThreadsStage>.Instance, _Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Publish(ctx);
        await new BindReviewFixTargetsStage(_Source, _Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new CompleteReviewSourceStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
    }
    private Task Resume(ReviewContext ctx)
    {
        ctx.ResumeFixContinuation = true;
        return new ResumeReviewSourceStage(_Source, _Store,
            [new BeginRunStage(_Store), new PersistRunStage(_Store), new TriageThreadsStage(_Source, NullLogger<TriageThreadsStage>.Instance, _Store), new PublishFindingsStage(_Source, _Store, NullLogger<PublishFindingsStage>.Instance),
                new BindReviewFixTargetsStage(_Source, _Store), new CompleteReviewSourceStage(_Store)])
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
    }
    private Task Continue(ReviewContext ctx) => new ContinueReviewFixesStage(_Source, _Store, _Pool, _Git, _Agent, null)
        .ExecuteAsync(ctx, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("closed", false, false)]
    [InlineData("missing", false, false)]
    [InlineData("owner", false, false)]
    [InlineData("anchor", false, false)]
    [InlineData("closed", true, false)]
    [InlineData("missing", true, false)]
    [InlineData("owner", true, false)]
    [InlineData("anchor", true, false)]
    [InlineData("closed", false, true)]
    [InlineData("missing", false, true)]
    [InlineData("owner", false, true)]
    [InlineData("anchor", false, true)]
    [InlineData("head", false, true)]
    [InlineData("closed", true, true)]
    [InlineData("missing", true, true)]
    [InlineData("owner", true, true)]
    [InlineData("anchor", true, true)]
    [InlineData("head", true, true)]
    public async Task Frozen_unselected_update_never_becomes_a_new_root(string change, bool resume, bool afterAttempt)
    {
        var ct = TestContext.Current.CancellationToken;
        _Source.Threads = [new(9, "other-key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, "original report", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        using var ctx = Context(false);
        var update = ctx.Validation.AcceptedFindings[0] with
        {
            DedupeKey = "other-key", RuleId = "not-fixable",
            Comparison = new("head-sha", FindingComparisonStatus.NoMatch, [], "new information", DateTimeOffset.UtcNow)
        };
        ctx.Validation = ctx.Validation with { AcceptedFindings = [.. ctx.Validation.AcceptedFindings, update] };
        ctx.ComparisonThreads = _Source.Threads.ToArray();
        await Selector(Options()).ExecuteAsync(ctx, ct);
        Assert.Single(ctx.FixContinuation!.Selection.Items);
        Assert.Equal(9, ctx.FixContinuation.Selection.SourceReview!.FindingTargets["other-key"].ExistingThreadId);
        void ChangeTarget()
        {
            if (change == "missing") _Source.Threads.RemoveAll(thread => thread.Id == 9);
            else if (change == "head") _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
            else
            {
                var index = _Source.Threads.FindIndex(thread => thread.Id == 9);
                _Source.Threads[index] = change switch
                {
                    "closed" => _Source.Threads[index] with { Status = ReviewThreadStatus.Closed },
                    "owner" => _Source.Threads[index] with { Comments = [new("other-bot", "Other", true, "original report", DateTimeOffset.UtcNow)] },
                    _ => _Source.Threads[index] with { Anchor = new("a.cs", 2, 2) }
                };
            }
        }
        if (!afterAttempt) ChangeTarget();
        else _Store.AfterFindingPublicationAttempted = (_, key, attempted) =>
        {
            if (key != "other-key" || !attempted) return;
            _Store.AfterFindingPublicationAttempted = null;
            ChangeTarget();
        };
        if (resume) await new BeginRunStage(_Store).ExecuteAsync(ctx, ct);

        var failure = await Record.ExceptionAsync(() => resume ? Resume(ctx) : Source(ctx));

        Assert.DoesNotContain(_Source.PostedFindings, post => post.Finding.DedupeKey == "other-key");
        Assert.DoesNotContain(_Source.Replies, reply => reply.ThreadId == 9);
        if (change == "head") Assert.IsType<PrHeadChangedException>(failure);
        else Assert.IsType<InvalidOperationException>(failure);
        Assert.False((await _Store.GetFixContinuationAsync(ctx.RunId, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Source_binding_never_uses_another_bots_thread_and_separates_old_target_from_current_edit_range(bool ownTarget)
    {
        _Source.Threads = [new(1, "key", ReviewThreadStatus.Active,
            [new("other-bot", "Other", true, "foreign report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))];
        if (ownTarget) _Source.Threads.Add(new(9, "key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, _Source.User.DisplayName, true, "older owned report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3)));
        using var ctx = Context(false);
        ctx.Validation.AcceptedFindings[0].Comparison = new("head-sha", FindingComparisonStatus.NoMatch, [], "new impact", DateTimeOffset.UtcNow);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx); await Continue(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.Equal(ownTarget ? 9 : 1000, checkpoint.Progress[0].ThreadId);
        Assert.Equal(1, Assert.Single(_Source.PostedSuggestions).Anchor.StartLine);
        Assert.All(_Source.Replies, reply => Assert.NotEqual(1, reply.ThreadId));
        Assert.Equal(ownTarget ? 0 : 1, _Source.PostedFindings.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Suggestion_recovery_after_head_movement_requires_positive_current_bot_output(bool owned)
    {
        using var ctx = Context(true);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx);
        _Source.RetainPublicationEvidence = owned;
        _Source.AfterSuggestionPost = () => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Continue(ctx));
        _Source.AfterSuggestionPost = null; _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        if (!owned)
        {
            var posted = Assert.Single(_Source.PostedSuggestions);
            _Source.Threads.Add(new(posted.ThreadId, null, ReviewThreadStatus.Active,
                [new("another-bot", "Other", true, posted.Body, DateTimeOffset.UtcNow)], posted.Anchor));
        }
        if (owned) await Continue(ctx);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => Continue(ctx));
        Assert.Single(_Source.PostedSuggestions);
        Assert.Equal(owned ? 1 : 0, _Source.Replies.Count);
        Assert.Equal(2, _Chat.Calls);
        Assert.Equal(owned, (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Supersession_preserves_invisible_source_attempts_until_positive_proof(bool summary, bool visible)
    {
        using var ctx = Context(summary);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.RetainPublicationEvidence = visible;
        _Source.AfterPost = () => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Publish(ctx));
        _Source.AfterPost = null;
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        if (!visible)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(ctx));
            Assert.False((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
            Assert.False((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.Progress[0].SourceReviewPersisted);
            if (summary) _Source.Threads.Add(new(1000, null, ReviewThreadStatus.Active,
                [new(_Source.User.Id, "Bot", true, Assert.Single(_Source.GeneralComments), DateTimeOffset.UtcNow)]));
            else _Source.Threads.Add(new(1000, "key", ReviewThreadStatus.Active,
                [new(_Source.User.Id, "Bot", true, Assert.Single(_Source.PostedFindingBodies), DateTimeOffset.UtcNow)], new("a.cs", 1, 1)));
        }
        await Resume(ctx);
        await Continue(ctx);
        Assert.True((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
        Assert.Equal(1, _Source.PostedFindings.Count + _Source.GeneralComments.Count);
        Assert.Equal(0, _Chat.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_started_suggestion_and_untouched_candidate_drain_after_head_movement(bool ready)
    {
        using var ctx = Context(true);
        _Source.Threads.Add(new(8, null, ReviewThreadStatus.Active,
            [new(_Source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 2, 2)));
        ctx.Fetch = ctx.Fetch with { Threads = _Source.Threads.ToArray() };
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        var intent = new FixPublicationIntent("frozen output", new("a.cs", 1, 1), "thread-7");
        checkpoint = await _Store.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, "thread-7",
            checkpoint.Progress[0] with { Status = FixContinuationStatus.PublicationReady, Publication = intent }, TestContext.Current.CancellationToken);
        if (!ready)
            checkpoint = await _Store.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, "thread-7",
                checkpoint.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "confirmed" }, TestContext.Current.CancellationToken);
        else _Source.Threads.Add(new(999, null, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, intent.Body, DateTimeOffset.UtcNow)], intent.Anchor));
        var before = checkpoint.Progress[0];
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Continue(ctx);
        checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.Equal(intent, checkpoint.Progress[0].Publication);
        if (!ready) Assert.Equal(before, checkpoint.Progress[0]);
        Assert.Equal("source branch changed before fixing", checkpoint.Progress[1].Outcome);
        Assert.False(checkpoint.Progress[0].SourceSuperseded);
        Assert.Empty(_Source.PostedSuggestions); Assert.Empty(_Git.Commits); Assert.Equal(0, _Chat.Calls);
    }

    [Fact]
    public async Task Frozen_triage_reply_disconnect_never_blindly_reposts()
    {
        using var ctx = Context(true);
        _Source.Threads.Add(new(9, "old-key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, "old finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1)));
        ctx.Fetch = ctx.Fetch with { Threads = _Source.Threads.ToArray() };
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        var stage = new TriageThreadsStage(_Source, NullLogger<TriageThreadsStage>.Instance, _Store);
        await Assert.ThrowsAsync<IOException>(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        _Source.AfterReply = null;
        ctx.ResumeFixContinuation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Single(_Source.Replies);
    }

    [Fact]
    public async Task Superseded_existing_thread_update_needs_its_actual_update_body_not_just_owned_root()
    {
        _Source.Threads = [new(9, "key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, "original report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))];
        using var ctx = Context(false);
        ctx.Validation.AcceptedFindings[0].Comparison = new("head-sha", FindingComparisonStatus.NoMatch, [], "new information", DateTimeOffset.UtcNow);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("accepted update, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Publish(ctx));
        _Source.AfterReply = null; _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(ctx));
        Assert.False((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
        Assert.False(Assert.Single(Assert.Single(_Store.Runs).Findings).Published);
        var reply = Assert.Single(_Source.Replies);
        var thread = Assert.Single(_Source.Threads);
        var targetIntent = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.Selection.Items[0].SourceTarget!;
        _Source.Threads[0] = thread with { Anchor = targetIntent.NewAnchor, Comments = [
            new(_Source.User.Id, "Bot", true, targetIntent.NewBody, DateTimeOffset.UtcNow),
            new(_Source.User.Id, "Bot", true, reply.Text, DateTimeOffset.UtcNow)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(ctx));
        _Source.Threads[0] = thread with { Comments = [.. thread.Comments,
            new(_Source.User.Id, "Bot", true, reply.Text, DateTimeOffset.UtcNow), new("human", "Human", false, "newer", DateTimeOffset.UtcNow)] };
        await Resume(ctx); await Continue(ctx);
        Assert.True((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
        Assert.Equal(9, Assert.Single(Assert.Single(_Store.Runs).Findings).ThreadId);
        Assert.Single(_Source.Replies); Assert.Empty(_Source.PostedFindings); Assert.Empty(_Source.StatusChanges);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Source_reply_and_status_journal_reconciles_exact_evidence_below_new_human_comments(bool triage)
    {
        using var ctx = Context(false);
        _Source.Threads.Add(triage
            ? new(9, "old-key", ReviewThreadStatus.Active, [new(_Source.User.Id, "Bot", true, "old report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))
            : new(8, null, ReviewThreadStatus.Active, [new(_Source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("outside.cs", 1, 1)));
        ctx.Fetch = ctx.Fetch with { Threads = _Source.Threads.ToArray() };
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.AfterPost = () => _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        if (triage) _Source.RetainPublicationEvidence = false;
        await Assert.ThrowsAsync<IOException>(() => Source(ctx));
        _Source.AfterPost = null; _Source.AfterReply = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(ctx));
        var reply = Assert.Single(_Source.Replies);
        var index = _Source.Threads.FindIndex(t => t.Id == reply.ThreadId);
        var thread = _Source.Threads[index];
        _Source.Threads[index] = thread with { Comments = [.. thread.Comments,
            new(_Source.User.Id, "Bot", true, reply.Text, DateTimeOffset.UtcNow), new("human", "Human", false, "newer", DateTimeOffset.UtcNow)] };
        _Source.RetainPublicationEvidence = true;
        await Resume(ctx); await Continue(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.True(Assert.Single(checkpoint.Progress[0].SourceDeliveries).ReplyDelivered);
        if (triage) Assert.True(Assert.Single(checkpoint.Progress[0].SourceDeliveries).StatusSuperseded);
        Assert.Single(_Source.Replies, r => r.ThreadId == reply.ThreadId);
        Assert.DoesNotContain(_Source.StatusChanges, s => s.ThreadId == reply.ThreadId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Source_status_retry_does_not_repeat_confirmed_reply(bool statusFailure)
    {
        using var ctx = Context(true);
        _Source.Threads.Add(new(9, "old-key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, "old report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3)));
        ctx.Fetch = ctx.Fetch with { Threads = _Source.Threads.ToArray() };
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        if (statusFailure) _Source.AfterStatus = () => throw new IOException("accepted status, disconnected");
        else _Source.AfterReply = (_, _) => throw new IOException("accepted reply, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Source(ctx));
        _Source.AfterStatus = null; _Source.AfterReply = null;
        await Resume(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        var delivery = Assert.Single(checkpoint.Progress[0].SourceDeliveries);
        Assert.True(delivery.ReplyDelivered); Assert.True(delivery.StatusSettled); Assert.False(delivery.StatusSuperseded);
        Assert.Single(_Source.Replies); Assert.Single(_Source.StatusChanges, s => s.ThreadId == 9);
    }

    [Fact]
    public async Task Resumed_source_preserves_original_rejected_observations_and_review_metadata()
    {
        using var ctx = Context(false);
        var rejected = new RichFinding { DedupeKey = "rejected", RuleId = Rule, Title = "Rejected", Severity = "low",
            Category = "bug", Description = "not reproducible", Anchor = new("a.cs", 1, 1) };
        ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with { Findings = [.. ctx.RequireResult().Findings, rejected] } };
        ctx.ObserveValidation(rejected, FindingValidationStatus.Rejected, "not-reproducible");
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var originalDiagnostics = Assert.Single(_Store.Runs).Diagnostics;
        ctx.Reasoning = ctx.Reasoning with { Result = new() { Narrative = new() { ReviewSummary = "recovery shell" },
            Findings = ctx.Validation.AcceptedFindings, Uncertainties = [] } };
        await Resume(ctx);
        var saved = Assert.Single(_Store.Runs);
        Assert.Equal(2, saved.FindingObservations!.Count);
        Assert.Equal(FindingValidationStatus.Rejected, saved.FindingObservations.Single(o => o.DedupeKey == "rejected").Validation);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(originalDiagnostics), System.Text.Json.JsonSerializer.Serialize(saved.Diagnostics));
        Assert.DoesNotContain(saved.Findings, row => row.DedupeKey == "rejected");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Source_summary_disconnect_requires_exact_current_bot_evidence(bool visible)
    {
        using var ctx = Context(true);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.RetainPublicationEvidence = visible;
        _Source.AfterPost = () => throw new IOException("accepted summary, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Source(ctx));
        _Source.AfterPost = null;
        if (visible) await Resume(ctx);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => Resume(ctx));
        Assert.Single(_Source.GeneralComments);
        Assert.Equal(visible, (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.Progress[0].SourceReviewPersisted);
    }

    [Fact]
    public async Task Superseded_source_before_first_host_write_finishes_without_stale_publication_or_edits()
    {
        using var ctx = Context(true);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Resume(ctx);
        await Continue(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.True(checkpoint.Progress[0].SourceSuperseded);
        Assert.False(Assert.Single(_Store.Runs).Success);
        Assert.Empty(_Source.GeneralComments); Assert.Empty(_Git.Commits); Assert.Equal(0, _Chat.Calls);
        Assert.Contains("branch changed", Assert.Single(_Source.Replies).Text);
    }

    [Theory]
    [InlineData(false, AutoFixPublishMode.Suggestion)]
    [InlineData(true, AutoFixPublishMode.Suggestion)]
    [InlineData(false, AutoFixPublishMode.CommitOnHead)]
    [InlineData(true, AutoFixPublishMode.CommitOnHead)]
    public async Task Selected_source_is_plain_and_private_continuation_honors_both_origins_and_modes(bool command, AutoFixPublishMode mode)
    {
        using var ctx = Context(command);
        await Selector(Options(mode)).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(_Root, "a.cs")));
        Assert.Empty(_Source.PostedFindings);
        await Source(ctx);
        Assert.All(_Source.PostedFindings, f => Assert.Null(f.Finding.AppliedFix));
        await Continue(ctx);
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(_Root, "a.cs")));
        Assert.Equal(mode == AutoFixPublishMode.CommitOnHead ? 1 : 0, _Git.Pushes.Count);
        Assert.Equal(mode == AutoFixPublishMode.Suggestion ? 1 : 0, _Source.PostedSuggestions.Count);
        Assert.Equal(command ? 2 : 0, _Chat.Calls);
        Assert.True(Assert.Single(_Store.Runs).Success);
    }

    [Theory]
    [InlineData("duplicate", false)]
    [InlineData("no-key", false)]
    [InlineData("no-anchor", false)]
    [InlineData("downgraded", false)]
    [InlineData("missing", false)]
    [InlineData("outside", false)]
    [InlineData("unsafe", false)]
    [InlineData("declined", false)]
    [InlineData("new", true)]
    [InlineData("comparison", true)]
    [InlineData("allow-all", true)]
    public async Task Selector_preserves_automatic_eligibility_without_checkout_writes(string scenario, bool selected)
    {
        using var ctx = Context(false);
        var finding = ctx.Validation.AcceptedFindings[0];
        if (scenario == "duplicate") finding.Comparison = new("head-sha", FindingComparisonStatus.Duplicate, [7], "same", DateTimeOffset.UtcNow);
        if (scenario == "no-key") finding = finding with { DedupeKey = null };
        if (scenario == "no-anchor") finding = finding with { Anchor = null };
        if (scenario == "downgraded") finding.AnchorDowngraded = true;
        if (scenario == "missing") File.Delete(Path.Combine(_Root, "a.cs"));
        if (scenario == "outside") ctx.Fetch = ctx.Fetch with { ChangedFileManifest = [] };
        if (scenario == "unsafe") finding = finding with { Anchor = new("../a.cs", 1, 1) };
        if (scenario == "comparison") finding.Comparison = new("head-sha", FindingComparisonStatus.NoMatch, [], "changed", DateTimeOffset.UtcNow);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
        var options = scenario == "allow-all" ? new AutoFixOptions
        {
            Enabled = true, AllowedAuthors = [_Source.Pr.CreatorId], AllowAllRules = true,
        } : Options();
        var selector = scenario == "declined"
            ? new SelectReviewFixesStage(new FindingFixerRegistry([new StubFixer(Rule)]), options, _Store)
            : Selector(options);
        await selector.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(selected, ctx.FixContinuation is not null);
        if (selected) Assert.Single(ctx.FixContinuation!.Selection.Items);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Git.Commits);
        Assert.Equal(0, _Chat.Calls);
        if (scenario != "missing") Assert.Equal("old\n", File.ReadAllText(Path.Combine(_Root, "a.cs")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selector_command_enablement_is_independent_of_registered_rule_intersection(bool enabled)
    {
        using var ctx = Context(true);
        await Selector(new AutoFixOptions { Enabled = true, AllowedAuthors = [_Source.Pr.CreatorId],
            AllowedRuleIds = ["not-registered"], EnableThreadFixCommands = enabled })
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(enabled, ctx.FixContinuation is not null);
        if (enabled) Assert.Equal(7, Assert.Single(ctx.FixContinuation!.Selection.Items).Command!.ThreadId);
        Assert.Equal(0, _Chat.Calls);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("empty-authors")]
    [InlineData("denied-author")]
    [InlineData("display-name-only")]
    [InlineData("empty-creator")]
    [InlineData("already-handled")]
    [InlineData("outside")]
    [InlineData("no-rule")]
    public async Task Denied_work_is_not_selected_for_editing(string denial)
    {
        using var ctx = Context(denial != "no-rule");
        var options = Options();
        if (denial == "disabled") options = Options(enabled: false);
        if (denial == "empty-authors") options = Options(authors: []);
        if (denial == "denied-author") options = Options(authors: ["other"]);
        if (denial == "display-name-only") options = Options(authors: [_Source.Pr.CreatorName]);
        if (denial == "empty-creator") ctx.Fetch = ctx.Fetch with { PullRequest = _Source.Pr with { CreatorId = "" } };
        if (denial == "no-rule") options = Options(rules: ["unregistered"]);
        if (denial == "outside") ctx.Fetch = ctx.Fetch with { ChangedFileManifest = [] };
        if (denial == "already-handled")
            _Store.Runs.Add(new(Guid.NewGuid(), Key, "head-sha", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
                [new("thread-7", "commanded-fix", "low", "audit", "a.cs", 1, 7)]));
        await Selector(options).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Null(ctx.FixContinuation);
        Assert.Equal(0, _Chat.Calls);
        Assert.Equal("old\n", File.ReadAllText(Path.Combine(_Root, "a.cs")));
        if (denial is not ("disabled" or "no-rule" or "empty-creator")) Assert.Single(ctx.AutoFix.FixCommandReplies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_selected_work_is_abandoned_truthfully_when_head_moves_before_editing(bool command)
    {
        using var ctx = Context(command);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Continue(ctx);
        Assert.True((await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
        Assert.Empty(_Git.Commits);
        Assert.Equal(0, _Chat.Calls);
        if (command) Assert.Contains("branch changed", Assert.Single(_Source.Replies).Text);
    }

    [Fact]
    public async Task Selection_write_failure_precedes_all_host_writes()
    {
        using var ctx = Context(false);
        _Store.ThrowOnFixContinuationWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Empty(_Source.PostedFindings); Assert.Empty(_Source.GeneralComments); Assert.Empty(_Git.Commits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Accepted_source_finding_disconnect_reconciles_only_with_exact_current_bot_evidence(bool visible)
    {
        using var ctx = Context(false);
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new BeginRunStage(_Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        _Source.RetainPublicationEvidence = visible;
        _Source.AfterPost = () => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Publish(ctx));
        _Source.AfterPost = null;
        if (visible) { await Publish(ctx); await new BindReviewFixTargetsStage(_Source, _Store).ExecuteAsync(ctx, TestContext.Current.CancellationToken); }
        else await Assert.ThrowsAsync<InvalidOperationException>(() => Publish(ctx));
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Git.Commits);
    }

    [Fact]
    public async Task Incomplete_commit_command_delivers_the_existing_truthful_incomplete_reply()
    {
        using var ctx = Context(true);
        _Chat.Reset(ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "a.cs",
            ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = HashLine.Of("old"), ["replacement"] = "new" } } })));
        await Selector(Options(AutoFixPublishMode.CommitOnHead)).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx);
        await Continue(ctx);
        Assert.Contains("did not complete", Assert.Single(_Source.Replies).Text);
        Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Plain_decline_disconnect_remains_pending_until_exact_delivery_proof(bool visible)
    {
        using var ctx = Context(true);
        _Chat.Reset(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined." })));
        await Selector(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Source(ctx);
        _Source.RetainPublicationEvidence = visible;
        _Source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Continue(ctx));
        var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!;
        Assert.False(checkpoint.IsComplete);
        Assert.Equal(FixContinuationStatus.Skipped, Assert.Single(checkpoint.Progress).Status);
        Assert.True(checkpoint.Progress[0].PlainDelivery!.Attempted);
        Assert.False(checkpoint.Progress[0].PlainDelivery!.Delivered);
        _Source.AfterReply = null;
        if (visible) await Continue(ctx);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => Continue(ctx));
        Assert.Single(_Source.Replies);
        Assert.Equal(visible, (await _Store.GetFixContinuationAsync(ctx.RunId, TestContext.Current.CancellationToken))!.IsComplete);
    }
}

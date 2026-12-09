using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

/// <summary>Create historical source journals with real stages, then exercise the production legacy resume graph.</summary>
public sealed class CoreReplayConfiguredTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "core-replay-" + Guid.NewGuid().ToString("N"));
    private static readonly PrKey Key = new("o", "p", "r", 1);
    private readonly FakePullRequestSource _Source = new() { RetainPublicationEvidence = true,
        ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
    private readonly FakeFindingStore _Store = new();
    private readonly FakeGitOps _Git = new() { LocalHeadSha = "head-sha" };
    private readonly ScriptedChatClient _Chat = new(
        ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
        ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
    private readonly ReviewRequest _Request = new(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
    private IPipelineBuilder Builder(bool finding = false)
    {
        var original = finding ? "var stаte = 1;\n" : "old\n";
        _Git.Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + original;
        _Git.AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), original);
        return PipelineBuilderTestFactory.Create(_Source, _Store, _Git, new FakeChatClientFactory(_Chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowAllRules = true,
                AllowedAuthors = [_Source.Pr.CreatorId] },
            findingFixers: [new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier")],
            legacySource: true);
    }
    public CoreReplayConfiguredTests() => Directory.CreateDirectory(Path.Combine(_Root, "findings"));
    public void Dispose() => Directory.Delete(_Root, true);
    private ReviewThread Command(int id, string path = "a.cs", int line = 1) => new(id, null, ReviewThreadStatus.Active,
        [new(_Source.Pr.CreatorId, "Creator", false, "/fixit", _Request.EnqueuedAt)], new(path, line, line));
    private ReviewThread OldFinding() => new(9, "old-key", ReviewThreadStatus.Active,
        [new(_Source.User.Id, "Bot", true, "old finding", _Request.EnqueuedAt)], new("a.cs", 3, 3));
    private async Task<FixContinuation?> Checkpoint()
    {
        var checkpoint = await _Store.GetFixContinuationAsync(_Request.RunId, TestContext.Current.CancellationToken);
        if (checkpoint is not null)
        {
            Assert.NotNull(checkpoint.Selection.SourceReview);
            Assert.Null(checkpoint.Selection.SourcePublicationRunId);
            Assert.Null(await _Store.GetSourcePublicationAsync(_Request.RunId, TestContext.Current.CancellationToken));
        }
        return checkpoint;
    }
    private async Task Run(IPipelineBuilder builder, bool resume, Func<bool>? guard = null)
    {
        using var ctx = new ReviewContext(Key, _Request.EnqueuedAt, _Request.RunId) { PublishGuard = guard ?? (() => true),
            ResumeFixContinuation = resume, FixContinuation = resume ? await Checkpoint() : null,
            SourceReviewPersisted = resume && (await Checkpoint())!.Progress[0].SourceReviewPersisted };
        await builder.Build(RunKind.Review, _Request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
    }
    private void AddEvidence(int id, string body, bool human = true)
    {
        var index = _Source.Threads.FindIndex(t => t.Id == id);
        _Source.Threads[index] = _Source.Threads[index] with { Comments = [.. _Source.Threads[index].Comments,
            new(_Source.User.Id, "Bot", true, body, DateTimeOffset.UtcNow),
            .. human ? new[] { new ThreadComment("human", "Human", false, "new discussion", DateTimeOffset.UtcNow.AddSeconds(1)) } : []] };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Configured_supersession_never_acknowledges_invisible_source_attempts(bool finding, bool visible)
    {
        if (!finding) _Source.Threads = [Command(7)];
        var builder = Builder(finding);
        _Source.RetainPublicationEvidence = visible;
        _Source.AfterPost = () => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        var original = (await Checkpoint())!.Selection.SourceReview!;
        _Source.AfterPost = null; _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        if (!visible)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, true));
            Assert.False((await Checkpoint())!.IsComplete);
            Assert.False((await Checkpoint())!.Progress[0].SourceReviewPersisted);
            Assert.False(await _Store.IsExecutionFinalizedAsync(_Request.RunId, TestContext.Current.CancellationToken));
            _Source.Threads.Add(new(1000, finding ? original.Findings[0].DedupeKey : null, ReviewThreadStatus.Active,
                [new(_Source.User.Id, "Bot", true, finding ? Assert.Single(_Source.PostedFindingBodies) : Assert.Single(_Source.GeneralComments), DateTimeOffset.UtcNow)],
                finding ? new("a.cs", 1, 1) : null));
        }
        await Run(builder, true);
        var checkpoint = (await Checkpoint())!;
        Assert.True(checkpoint.IsComplete);
        Assert.False(Assert.Single(_Store.Runs).Success);
        Assert.Equal(original.Run.StartedAt, Assert.Single(_Store.Runs).StartedAt);
        Assert.Equal(1, _Source.PostedFindings.Count + _Source.GeneralComments.Count);
        Assert.Equal(1, _Chat.Calls); Assert.Empty(_Git.Commits); Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Frozen_source_reply_waits_for_exact_evidence_even_below_a_new_human_comment(bool triage, bool moveHead)
    {
        _Source.Threads = [Command(7), triage ? OldFinding() : Command(8, "outside.cs")];
        var builder = Builder();
        _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("accepted reply, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Source.AfterReply = null;
        var reply = Assert.Single(_Source.Replies);
        if (moveHead) _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, true));
        Assert.Single(_Source.Replies);
        Assert.False((await Checkpoint())!.IsComplete);
        var write = Assert.Single((await Checkpoint())!.Selection.SourceReview!.Writes);
        Assert.True(Assert.Single((await Checkpoint())!.Progress[0].SourceDeliveries).ReplyAttempted);
        // A different run's same prose is not proof of this immutable operation.
        AddEvidence(reply.ThreadId, reply.Text.Replace(_Request.RunId.ToString("N"), Guid.NewGuid().ToString("N")), human: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, true));
        AddEvidence(reply.ThreadId, reply.Text);
        _Source.RetainPublicationEvidence = true;
        await Run(builder, true);
        var checkpoint = (await Checkpoint())!;
        Assert.True(checkpoint.IsComplete);
        Assert.True(Assert.Single(checkpoint.Progress[0].SourceDeliveries).ReplyDelivered);
        Assert.Equal(write, Assert.Single(checkpoint.Selection.SourceReview!.Writes));
        Assert.Single(_Source.Replies, r => r.ThreadId == reply.ThreadId);
        Assert.DoesNotContain(_Source.StatusChanges, s => s.ThreadId == reply.ThreadId);
        Assert.Equal(moveHead ? 1 : 2, _Chat.Calls);
        Assert.DoesNotContain(checkpoint.Selection.Items, i => i.Command?.ThreadId == 8);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Followup_checkpoint_between_early_shell_and_data_recovers_without_freezing_full_kind_or_replaying_review(bool moved)
    {
        _Source.Threads = [Command(7)];
        var priorAt = _Request.EnqueuedAt.AddDays(-1);
        _Store.LastRun = new(Key, "prior-head", priorAt, ["carried"], [new("carried", "rule", "high", "Prior identity", "a.cs", 1, 99)]);
        var builder = Builder();
        _Store.AfterFixContinuationCreate = _ => throw new IOException("checkpoint saved before data");
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Store.AfterFixContinuationCreate = null;
        var shell = Assert.Single(_Store.Runs);
        Assert.Null(shell.FindingObservations); Assert.Empty(shell.Findings); Assert.Equal(ReviewKind.Full, shell.Kind);
        var frozen = (await Checkpoint())!.Selection.SourceReview!;
        Assert.Equal(ReviewKind.FollowUp, frozen.Run.Kind);
        Assert.Equal(shell.StartedAt, frozen.Run.StartedAt);
        if (moved) _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        await Run(builder, true);
        var completed = Assert.Single(_Store.Runs);
        Assert.Equal(!moved, completed.Success); Assert.Equal(ReviewKind.FollowUp, completed.Kind);
        Assert.Equal(shell.StartedAt, completed.StartedAt);
        Assert.Equal("carried", Assert.Single(completed.Findings).DedupeKey);
        Assert.Equal(99, Assert.Single(completed.Findings).ThreadId);
        Assert.Equal(moved ? 1 : 2, _Chat.Calls);
        Assert.True((await Checkpoint())!.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_persisted_bit_never_shortcuts_a_pending_source_journal_or_replaces_durable_data(bool moved)
    {
        var ct = TestContext.Current.CancellationToken;
        _Source.Threads = [Command(7), OldFinding()];
        var builder = Builder();
        _Source.RetainPublicationEvidence = false;
        _Source.AfterReply = (_, _) => throw new IOException("accepted source reply, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Source.AfterReply = null;
        var checkpoint = (await Checkpoint())!;
        var frozen = checkpoint.Selection.SourceReview!;
        var reply = Assert.Single(_Source.Replies);
        var summaryId = await _Source.PostGeneralCommentAsync(_Request.Pr, frozen.SummaryBody, null, ct);
        var data = (await _Store.GetRunAsync(_Request.RunId, ct))!;
        Assert.False(data.Success); Assert.Null(data.CompletedAt); Assert.NotNull(data.FindingObservations);
        await _Store.CompleteRunAsync(data.Id, data.Pr, data.HeadSha, data.StartedAt, DateTimeOffset.UtcNow, ct);
        await _Store.AdvanceFixContinuationAsync(data.Id, checkpoint.Revision, checkpoint.Selection.Items[0].Key,
            checkpoint.Progress[0] with { SourceSummaryAttempted = true, SourceSummaryThreadId = summaryId, SourceReviewPersisted = true }, ct);
        using var binding = new ReviewContext(_Request.Pr, data.StartedAt, data.Id) { FixContinuation = checkpoint, PublishGuard = () => true };
        await new ReviewForge.Core.Pipeline.Stages.BindReviewFixTargetsStage(_Source, _Store).ExecuteAsync(binding, ct);
        var original = System.Text.Json.JsonSerializer.Serialize(await _Store.GetRunAsync(data.Id, ct));
        if (moved) _Source.Pr = _Source.Pr with { SourceCommitSha = "moved-after-source-completion" };
        var calls = _Chat.Calls;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, true));
        Assert.Equal(calls, _Chat.Calls); Assert.Single(_Source.Replies);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(await _Store.GetRunAsync(data.Id, ct)));
        AddEvidence(reply.ThreadId, reply.Text);
        _Source.RetainPublicationEvidence = true;
        await Run(builder, true);
        Assert.True((await Checkpoint())!.IsComplete);
        Assert.Single(_Source.Replies, r => r.ThreadId == reply.ThreadId);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(await _Store.GetRunAsync(data.Id, ct)));
    }

    [Theory]
    [InlineData("human")]
    [InlineData("anchor")]
    [InlineData("owner")]
    public async Task Status_is_suppressed_when_the_live_discussion_changes_after_reply(string change)
    {
        _Source.Threads = [Command(7), OldFinding()];
        var builder = Builder();
        _Source.AfterReply = (id, _) =>
        {
            if (id != 9) return;
            var thread = _Source.Threads.Single(t => t.Id == id);
            _Source.Threads[_Source.Threads.FindIndex(t => t.Id == id)] = change switch
            {
                "anchor" => thread with { Anchor = new("a.cs", 4, 4) },
                "owner" => thread with { Comments = [thread.Comments[0] with { AuthorId = "other-bot" }, .. thread.Comments.Skip(1)] },
                _ => thread with { Comments = [.. thread.Comments, new("human", "Human", false, "still discussing", DateTimeOffset.UtcNow)] },
            };
        };
        await Run(builder, false);
        var delivery = Assert.Single((await Checkpoint())!.Progress[0].SourceDeliveries);
        Assert.True(delivery.ReplyDelivered); Assert.True(delivery.StatusSuperseded);
        Assert.DoesNotContain(_Source.StatusChanges, s => s.ThreadId == 9);
        Assert.True((await Checkpoint())!.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interrupted_source_reply_and_status_are_independently_recoverable(bool afterStatus)
    {
        _Source.Threads = [Command(7), OldFinding()];
        var builder = Builder();
        if (afterStatus) _Source.AfterStatus = () => throw new IOException("accepted status, disconnected");
        else _Source.AfterReply = (id, _) => { if (id == 9) throw new IOException("accepted reply, disconnected"); };
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Source.AfterStatus = null; _Source.AfterReply = null;
        await Run(builder, true);
        Assert.Single(_Source.Replies, r => r.ThreadId == 9);
        Assert.Single(_Source.StatusChanges, s => s.ThreadId == 9);
        var delivery = Assert.Single((await Checkpoint())!.Progress[0].SourceDeliveries);
        Assert.True(delivery.ReplyDelivered); Assert.True(delivery.StatusSettled); Assert.False(delivery.StatusSuperseded);
        Assert.True((await Checkpoint())!.IsComplete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Configured_mixed_suggestions_preserve_A_and_supersede_only_untouched_B(bool ready, bool invisible)
    {
        _Source.Threads = [Command(7), Command(8, line: 2)];
        var builder = Builder();
        // Stop after source persistence and binding, before either selected command executes.
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            if (checkpoint.Progress[0].SourceReviewPersisted) throw new IOException("source persisted, interrupted");
        };
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Store.AfterFixContinuationAdvance = null;
        var checkpoint = (await Checkpoint())!;
        var intent = new FixPublicationIntent("frozen suggestion A", new("a.cs", 1, 1), "thread-7");
        checkpoint = await _Store.AdvanceFixContinuationAsync(_Request.RunId, checkpoint.Revision, "thread-7",
            checkpoint.Progress[0] with { Status = FixContinuationStatus.PublicationReady, Publication = intent, Outcome = "suggestion-attempted" }, TestContext.Current.CancellationToken);
        if (!ready)
            checkpoint = await _Store.AdvanceFixContinuationAsync(_Request.RunId, checkpoint.Revision, "thread-7",
                checkpoint.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "confirmed" }, TestContext.Current.CancellationToken);
        var before = checkpoint.Progress[0];
        var checkoutCount = _Git.Checkouts.Count;
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        if (ready && invisible)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, true));
            checkpoint = (await Checkpoint())!;
            Assert.False(checkpoint.IsComplete);
            Assert.Equal(before, checkpoint.Progress[0]);
            Assert.Equal(FixContinuationStatus.Selected, checkpoint.Progress[1].Status);
        }
        if (ready) _Source.Threads.Add(new(999, null, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "Bot", true, intent.Body, DateTimeOffset.UtcNow)], intent.Anchor));
        await Run(builder, true);
        checkpoint = (await Checkpoint())!;
        Assert.True(checkpoint.IsComplete);
        if (!ready) Assert.Equal(before, checkpoint.Progress[0]);
        Assert.Equal(intent, checkpoint.Progress[0].Publication);
        Assert.Equal("source branch changed before fixing", checkpoint.Progress[1].Outcome);
        Assert.Contains("branch changed", Assert.Single(_Source.Replies, r => r.ThreadId == 8).Text);
        Assert.False(checkpoint.Progress[0].SourceSuperseded);
        Assert.Empty(_Source.PostedSuggestions); Assert.Empty(_Git.Commits); Assert.Empty(_Git.Pushes); Assert.Equal(1, _Chat.Calls);
        Assert.Equal(checkoutCount, _Git.Checkouts.Count);
    }

    [Theory]
    [InlineData("finding")]
    [InlineData("summary")]
    [InlineData("triage")]
    [InlineData("denied")]
    public async Task Worker_keeps_invisible_source_obligations_pending_before_marker_and_ack_then_recovers(string kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "source-replay.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        if (kind != "finding") _Source.Threads = [Command(7)];
        if (kind == "triage") _Source.Threads.Add(OldFinding());
        if (kind == "denied") _Source.Threads.Add(Command(8, "outside.cs"));
        var builder = Builder(kind == "finding");
        var firstQueue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(firstQueue.TryEnqueue(_Request).Accepted);
        await using (var claimed = firstQueue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        _Source.RetainPublicationEvidence = false;
        if (kind is "finding" or "summary") _Source.AfterPost = () => throw new IOException("accepted, disconnected");
        else _Source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        await Assert.ThrowsAsync<IOException>(() => Run(builder, false));
        _Source.AfterPost = null; _Source.AfterReply = null;
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        var writesBefore = _Source.Replies.Count + _Source.PostedFindings.Count + _Source.GeneralComments.Count;
        async Task Drain(bool fulfilled)
        {
            time.Advance(TimeSpan.FromMinutes(11));
            var queue = new SqliteReviewQueue(connection, clock: time);
            var tracker = new RunTracker(); var claims = new InFlightClaims();
            using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
                builder, claims, _Store, NullLogger<ReviewWorker>.Instance, time);
            await worker.StartAsync(ct);
            try
            {
                for (var i = 0; i < 300 && tracker.Get(_Request.RunId)?.State is not (RunState.Completed or RunState.Failed); i++) await Task.Delay(10, ct);
                Assert.NotNull(tracker.Get(_Request.RunId));
                for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
                Assert.Equal(fulfilled ? 0 : 1, (await queue.GetPendingAsync([Key], ct)).Count);
            }
            finally { await worker.StopAsync(ct); }
            Assert.Equal(fulfilled, (await Checkpoint())!.IsComplete);
            Assert.Equal(fulfilled, await _Store.IsExecutionFinalizedAsync(_Request.RunId, ct));
        }
        await Drain(false);
        Assert.Equal(writesBefore, _Source.Replies.Count + _Source.PostedFindings.Count + _Source.GeneralComments.Count);
        if (kind is "triage" or "denied") AddEvidence(Assert.Single(_Source.Replies).ThreadId, Assert.Single(_Source.Replies).Text);
        else _Source.Threads.Add(new(1000, kind == "finding" ? (await Checkpoint())!.Selection.Items[0].Key : null,
            ReviewThreadStatus.Active, [new(_Source.User.Id, "Bot", true, kind == "finding"
                ? Assert.Single(_Source.PostedFindingBodies) : Assert.Single(_Source.GeneralComments), DateTimeOffset.UtcNow)],
            kind == "finding" ? new("a.cs", 1, 1) : null));
        _Source.RetainPublicationEvidence = true;
        await Drain(true);
        Assert.Equal(1, _Chat.Calls); Assert.Empty(_Git.Commits); Assert.Empty(_Git.Pushes);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Final_source_target_read_cannot_authorize_a_write_after_head_moves(bool status, bool userRead)
    {
        _Source.Threads = [Command(7), OldFinding()];
        var builder = Builder();
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            var delivery = checkpoint.Progress[0].SourceDeliveries.SingleOrDefault();
            if (delivery is null || !(status ? delivery.StatusAttempted : delivery.ReplyAttempted)) return;
            _Store.AfterFixContinuationAdvance = null;
            void MoveHead()
            {
                _Source.BeforeGetThreads = null;
                _Source.BeforeGetCurrentUser = null;
                _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
            }
            if (userRead) _Source.BeforeGetCurrentUser = MoveHead;
            else _Source.BeforeGetThreads = MoveHead;
        };

        var failure = await Record.ExceptionAsync(() => Run(builder, false));

        Assert.DoesNotContain(_Source.StatusChanges, change => change.ThreadId == 9);
        Assert.Equal(status ? 1 : 0, _Source.Replies.Count(reply => reply.ThreadId == 9));
        Assert.IsType<InvalidOperationException>(failure);
        Assert.False((await Checkpoint())!.IsComplete);
    }

    [Theory]
    [InlineData("claim-reply")]
    [InlineData("head-reply")]
    [InlineData("claim-status")]
    [InlineData("head-status")]
    [InlineData("human-status")]
    public async Task Durable_intent_does_not_authorize_a_write_after_guard_or_discussion_loss(string fault)
    {
        _Source.Threads = [Command(7), OldFinding()];
        var builder = Builder();
        var held = true;
        _Store.AfterFixContinuationAdvance = checkpoint =>
        {
            var d = checkpoint.Progress[0].SourceDeliveries.SingleOrDefault();
            if (d is null || (!fault.EndsWith("status", StringComparison.Ordinal) ? !d.ReplyAttempted : !d.StatusAttempted)) return;
            _Store.AfterFixContinuationAdvance = null;
            if (fault.StartsWith("claim", StringComparison.Ordinal)) held = false;
            else if (fault.StartsWith("head", StringComparison.Ordinal)) _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
            else
            {
                var index = _Source.Threads.FindIndex(t => t.Id == 9);
                _Source.Threads[index] = _Source.Threads[index] with { Comments = [.. _Source.Threads[index].Comments,
                    new("human", "Human", false, "new human revision", DateTimeOffset.UtcNow)] };
            }
        };
        if (fault == "human-status") await Run(builder, false, () => held);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => Run(builder, false, () => held));
        Assert.DoesNotContain(_Source.StatusChanges, s => s.ThreadId == 9);
        Assert.Equal(fault.EndsWith("reply", StringComparison.Ordinal) ? 0 : 1, _Source.Replies.Count(r => r.ThreadId == 9));
        if (fault != "human-status") Assert.False((await Checkpoint())!.IsComplete);
    }
}

using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class NoFixSourceStageTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly FakeFindingStore _Store = new();
    private readonly FakePullRequestSource _Source = new() { RetainPublicationEvidence = true };
    private readonly FakeChatClientFactory _Chat = new(new ScriptedChatClient(ScriptedChatClient.Text("{\"key\":\"key\",\"status\":\"NoMatch\",\"threadIds\":[],\"reason\":\"different claim\"}")));
    private readonly PrKey _Pr = new("o", "p", "r", 1);
    private PublishReviewSourceStage Stage => new(_Store, _Source,
        new FindingPublisher(_Store, _Source, _Store, _Chat), _Store, TimeProvider.System);

    private async Task<ReviewContext> Seed(string status, bool triage = false, ReviewerVote? clean = ReviewerVote.Approved,
        bool sameKey = false, bool regression = false, bool fixing = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Claim", Severity = "high",
            Category = "bug", Description = "Original description", Snippet = "old", Anchor = new("a.cs", 1, 1),
            Comparison = new(_Source.Pr.SourceCommitSha, FindingComparisonStatus.NoMatch, [], "No matching discussion", DateTimeOffset.UtcNow) };
        var observation = FindingEvidence.Model(finding, status switch {
            "unverified" => FindingVerificationStatus.Unverified, "failed" => FindingVerificationStatus.Failed,
            "rejected" => FindingVerificationStatus.Rejected, _ => FindingVerificationStatus.Confirmed });
        if (status == "missing") observation = observation with { ValidatedLocation = null };
        var run = new ReviewRun(Guid.NewGuid(), _Pr, _Source.Pr.SourceCommitSha, ReviewKind.FollowUp,
            DateTimeOffset.UtcNow, null, false, status == "empty" ? [] : [new("key", "bug", "high", "Claim", "a.cs", 1, null,
                FindingJson: JsonSerializer.Serialize(finding, Json))], FindingObservations: status == "empty" ? [] : [observation]);
        var writes = Array.Empty<FixSourceWrite>();
        if (triage)
        {
            var root = new ThreadComment(_Source.User.Id, "bot", true, "original root", run.StartedAt);
            var key = sameKey ? "key" : "old";
            _Source.Threads.Add(new(7, key, regression ? ReviewThreadStatus.Fixed : ReviewThreadStatus.Active, [root]));
            writes = [new("triage-0", 7, key, null, FixSourceComment.From(root)!, null, "literal source reply",
                regression ? ReviewThreadStatus.Active : ReviewThreadStatus.Fixed)];
        }
        await _Store.SaveRunAsync(run, ct);
        var envelope = SourcePublicationEnvelope.Bootstrap(new(run, _Source.Pr, _Source.User,
            new() { ReviewSummary = "Original narrative" }, [], [], writes, [],
            new(RunKind.Review, "Manual", true, null, run.StartedAt, run.HeadSha, [], ["a.cs"], fixing, clean),
            FixInputs: fixing ? new(new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.PerFix, null, null, 8),
                [new("key", FixOrigin.Deterministic, new("a.cs", 1, 1, "new", "Frozen proposal input"), null, null)]) : null));
        await _Store.CreateSourcePublicationAsync(envelope, ct);
        return new(_Pr, run.StartedAt, run.Id) { PublishGuard = () => true };
    }

    [Theory]
    [InlineData("confirmed", true)]
    [InlineData("unverified", false)]
    public async Task Frozen_fix_inputs_require_current_eligible_approval_and_only_reference_source(string status, bool selected)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed(status, fixing: true);
        await Stage.ExecuteAsync(ctx, ct);
        var envelope = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True(envelope.IsComplete);
        var checkpoint = await _Store.GetFixContinuationAsync(ctx.RunId, ct);
        if (!selected)
        {
            Assert.Null(checkpoint);
            Assert.Empty(envelope.FindingBindings);
            Assert.Contains("pending-human: 1", envelope.Progress.SummaryBody);
            return;
        }
        Assert.NotNull(checkpoint);
        Assert.Equal(ctx.RunId, checkpoint.Selection.SourcePublicationRunId);
        Assert.Null(checkpoint.Selection.SourceReview);
        Assert.Empty(checkpoint.Progress[0].SourceDeliveries);
        Assert.False(checkpoint.Progress[0].SourceReviewPersisted);
        Assert.NotNull(checkpoint.Progress[0].ThreadId);
        Assert.Contains("fixes planned/pending continuation: 1", envelope.Progress.SummaryBody);
        checkpoint.Selection.ValidateSourceReference(envelope);
        Assert.Throws<InvalidOperationException>(() => checkpoint.Selection.ValidateSourceReference(null));
        Assert.Throws<InvalidOperationException>(() => (checkpoint.Selection with { HeadSha = "other" }).ValidateSourceReference(envelope));
        Assert.Throws<InvalidOperationException>(() => (checkpoint.Selection with
            { Items = [checkpoint.Selection.Items[0] with { Key = "unselected" }] }).ValidateSourceReference(envelope));
        Assert.Throws<ArgumentException>(() => (checkpoint.Selection with { SourcePublicationRunId = Guid.NewGuid() }).Validate());
    }

    [Theory]
    [InlineData("empty", false)]
    [InlineData("confirmed", true)]
    [InlineData("unverified", true)]
    [InlineData("failed", true)]
    [InlineData("missing", true)]
    [InlineData("rejected", false)]
    public async Task Original_source_policy_attention_summary_and_completion(string status, bool attention)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed(status, triage: true);
        await Stage.ExecuteAsync(ctx, ct);
        var envelope = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True(envelope.IsComplete); Assert.True(ctx.SourceReviewPersisted);
        Assert.Equal(status == "confirmed" ? 1 : 0, envelope.FindingBindings.Length);
        Assert.Equal(status == "confirmed" ? 1 : 0, _Source.PostedFindings.Count);
        Assert.Equal(attention ? ReviewerVote.WaitingForAuthor : ReviewerVote.Approved, _Source.Votes.Last().Vote);
        Assert.Contains("Original narrative", envelope.Progress.SummaryBody);
        Assert.Contains("Publication snapshot", envelope.Progress.SummaryBody);
        Assert.Contains($"/dashboard/runs/{ctx.RunId}", envelope.Progress.SummaryBody);
        Assert.Contains(status == "unverified" ? "pending-human: 1" : "pending-human: 0", envelope.Progress.SummaryBody);
        if (status == "failed") Assert.Contains("verification-failed: 1", envelope.Progress.SummaryBody);
        if (status == "missing") Assert.Contains("evidence unavailable: 1", envelope.Progress.SummaryBody);
        if (status == "rejected") Assert.Contains("rejected candidates: 1", envelope.Progress.SummaryBody);
        Assert.All(envelope.Progress.Deliveries, d => { Assert.True(d.ReplyDelivered); Assert.True(d.StatusSettled); });
        Assert.Contains(_Source.StatusChanges, s => s.ThreadId == 7 && s.Status == ReviewThreadStatus.Fixed);
        Assert.True((await _Store.GetRunAsync(ctx.RunId, ct))!.Success);
        var posts = _Source.GeneralComments.Count;
        await Stage.ExecuteAsync(ctx, ct);
        Assert.Equal(posts, _Source.GeneralComments.Count);
    }

    [Theory]
    [InlineData(FindingDecisionState.Deferred, "deferred: 1")]
    [InlineData(FindingDecisionState.Rejected, "human-rejected: 1")]
    public async Task Human_judgment_never_auto_publishes_or_establishes_a_clean_run(FindingDecisionState state, string count)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("unverified");
        var original = (await _Store.GetRunAsync(ctx.RunId, ct))!;
        var id = original.FindingObservations![0].Id.ToString("N");
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(ctx.RunId, id, original.HeadSha,
            state, "Explicit review judgment", "header-key", DateTimeOffset.UtcNow, 1), 0, ct);
        await Stage.ExecuteAsync(ctx, ct);
        var source = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.Empty(source.FindingBindings);
        Assert.Empty(_Source.PostedFindings);
        Assert.Contains(count, source.Progress.SummaryBody);
        Assert.Contains("pending-human: 0", source.Progress.SummaryBody);
        Assert.Equal(ReviewerVote.WaitingForAuthor, _Source.Votes.Last().Vote);
        Assert.Equal(state, Assert.Single(await _Store.GetFindingDecisionsAsync(ctx.RunId, ct)).State);
    }

    [Fact]
    public async Task Clean_none_keeps_an_existing_waiting_vote_and_explains_the_dated_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", clean: null);
        await _Source.SetReviewerVoteAsync(_Pr, _Source.User.Id, ReviewerVote.WaitingForAuthor, ct);
        await Stage.ExecuteAsync(ctx, ct);
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(_Source.Votes).Vote);
        Assert.Contains("prior vote was not reset or refreshed", (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.Progress.SummaryBody);
    }

    [Theory]
    [InlineData("data")]
    [InlineData("policy")]
    [InlineData("plan")]
    [InlineData("summary")]
    public async Task Interrupted_source_restores_original_inputs_and_does_not_duplicate_policy_or_outputs(string window)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("confirmed");
        if (window == "policy") _Store.AfterFindingDecisionAppend = () => throw new IOException("append response lost");
        if (window == "plan") _Store.AfterSourceAdvanced = () => throw new IOException("freeze response lost");
        if (window == "summary") _Source.AfterPost = () => {
            if (_Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!.Progress.SummaryAttempted)
                throw new IOException("summary response lost"); };
        if (window != "data") Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var original = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.Snapshot;
        _Store.AfterFindingDecisionAppend = null; _Store.AfterSourceAdvanced = null; _Source.AfterPost = null;
        using var resumed = new ReviewContext(_Pr, DateTimeOffset.UtcNow.AddDays(1), ctx.RunId) { PublishGuard = () => true };
        await Stage.ExecuteAsync(resumed, ct);
        var final = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True(final.IsComplete);
        Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(final.Snapshot));
        Assert.Single(await _Store.GetFindingDecisionHistoryAsync(ctx.RunId, original.Run.FindingObservations![0].Id.ToString("N"), 100, ct));
        Assert.Single(_Source.PostedFindings); Assert.Single(_Source.GeneralComments);
    }

    [Fact]
    public async Task Moved_head_retires_untouched_source_and_none_clean_vote_preserves_previous_vote()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", clean: null);
        await Stage.ExecuteAsync(ctx, ct);
        Assert.Empty(_Source.Votes);
        using var moved = await Seed("confirmed", triage: true);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "new" };
        await Stage.ExecuteAsync(moved, ct);
        var source = (await _Store.GetSourcePublicationAsync(moved.RunId, ct))!;
        Assert.True(source.IsComplete); Assert.True(source.Progress.SourceSuperseded);
        Assert.Empty(source.FindingBindings); Assert.Null(source.Progress.SummaryThreadId);
        Assert.False((await _Store.GetRunAsync(moved.RunId, ct))!.Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Frozen_owned_update_survives_its_own_planned_triage_status_transition(bool regression)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("confirmed", triage: true, sameKey: true, regression: regression);
        await Stage.ExecuteAsync(ctx, ct);
        var source = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        var binding = Assert.Single(source.FindingBindings);
        Assert.Equal(7, binding.Intent.Target.ExistingThreadId);
        Assert.Empty(_Source.PostedFindings);
        Assert.Contains(_Source.Replies, r => r.ThreadId == 7 && r.Text == binding.Intent.Target.UpdateBody);
        Assert.False((await _Store.GetRunAsync(ctx.RunId, ct))!.FindingObservations![0].NewlyPosted);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("target", false)]
    [InlineData("approval", false)]
    [InlineData("head", true)]
    [InlineData("target", true)]
    [InlineData("approval", true)]
    public async Task Post_intent_drift_never_substitutes_a_root_and_unattempted_work_can_retire(string drift, bool fixing)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("confirmed", triage: true, sameKey: true, fixing: fixing);
        _Store.AfterFindingIntentCreated = () =>
        {
            _Store.AfterFindingIntentCreated = null;
            if (drift == "head") _Source.Pr = _Source.Pr with { SourceCommitSha = "new" };
            else if (drift == "target") _Source.Threads.Clear();
            else
            {
                var original = _Store.GetFindingDecisionsAsync(ctx.RunId, ct).GetAwaiter().GetResult().Single();
                _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(ctx.RunId, original.FindingId, original.HeadSha,
                    FindingDecisionState.Rejected, "not accepted", "header-key", DateTimeOffset.UtcNow, 2), 1, ct).GetAwaiter().GetResult();
            }
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Stage.ExecuteAsync(ctx, ct));
        Assert.Empty(_Source.PostedFindings);
        var row = (await _Store.GetRunAsync(ctx.RunId, ct))!.Findings.Single();
        Assert.NotNull(row.PublicationRetiredReason); Assert.False(row.PublicationAttempted);
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        if (fixing)
        {
            var checkpoint = (await _Store.GetFixContinuationAsync(ctx.RunId, ct))!;
            Assert.True(checkpoint.IsComplete); Assert.Null(checkpoint.Progress[0].ThreadId);
            Assert.Equal(drift == "head" ? FixContinuationStatus.Failed : FixContinuationStatus.Skipped, checkpoint.Progress[0].Status);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Uncalled_read_failure_retries_frozen_output_before_status_or_completion(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted) : state.Progress.SummaryAttempted)
                _Source.ThrowOnGetPullRequest = new IOException("transient preflight read");
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.Progress.SourceSuperseded);
        Assert.All(pending.Progress.Deliveries, d => Assert.False(d.ReplySuperseded));
        Assert.Empty(_Source.StatusChanges);
        Assert.False(pending.IsComplete);
        _Store.AfterSourceAdvanced = null; _Source.ThrowOnGetPullRequest = null;
        using var resumed = new ReviewContext(_Pr, ctx.StartedAt, ctx.RunId) { PublishGuard = () => true };
        await Stage.ExecuteAsync(resumed, ct);
        var final = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True(final.IsComplete);
        Assert.Single(_Source.GeneralComments);
        Assert.Equal(reply ? 1 : 0, _Source.Replies.Count);
        if (reply) Assert.Equal("literal source reply", _Source.Replies.Single().Text);
        Assert.Equal(pending.Progress.SummaryBody ?? final.Progress.SummaryBody, _Source.GeneralComments.Single());
    }

    [Theory]
    [InlineData(false, "user")]
    [InlineData(true, "user")]
    [InlineData(true, "thread")]
    public async Task Uncalled_identity_and_target_read_faults_are_retryable(bool reply, string read)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (!(reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted) : state.Progress.SummaryAttempted)) return;
            if (read == "user") _Source.BeforeGetCurrentUser = () => throw new IOException("identity unavailable");
            else _Source.ThrowOnGetThreads = new IOException("threads unavailable");
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.IsComplete); Assert.False(pending.Progress.SourceSuperseded);
        Assert.All(pending.Progress.Deliveries, d => Assert.False(d.ReplySuperseded));
        Assert.Empty(_Source.StatusChanges);
        _Store.AfterSourceAdvanced = null; _Source.BeforeGetCurrentUser = null; _Source.ThrowOnGetThreads = null;
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        Assert.Single(_Source.GeneralComments); Assert.Equal(reply ? 1 : 0, _Source.Replies.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Cleanup_cannot_adopt_newer_revision_or_overwrite_late_receipt(bool reply, bool receipt)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Source.BeforeGetPullRequest = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (!(reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted) : state.Progress.SummaryAttempted)) return;
            _Source.BeforeGetPullRequest = null;
            var progress = state.Progress;
            if (receipt) progress = reply
                ? progress with { Deliveries = [progress.Deliveries[0] with { ReplyDelivered = true }] }
                : progress with { SummaryThreadId = 99 };
            _Store.AdvanceSourcePublicationAsync(ctx.RunId, state.Revision, progress, ct).GetAwaiter().GetResult();
            throw new IOException("preflight interrupted by newer owner");
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.Progress.SummaryNotAttempted);
        Assert.All(pending.Progress.Deliveries, d => Assert.False(d.ReplyNotAttempted));
        Assert.Equal(receipt, reply ? pending.Progress.Deliveries[0].ReplyDelivered : pending.Progress.SummaryThreadId is not null);
        if (!receipt)
        {
            Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
            // Exact host evidence eventually resolves the unknown; no new host attempt is allowed.
            if (reply) _Source.Threads[0] = _Source.Threads[0] with { Comments = [.. _Source.Threads[0].Comments,
                new(_Source.User.Id, "bot", true, pending.Snapshot.Writes[0].Body!, DateTimeOffset.UtcNow)] };
            else _Source.Threads.Add(new(99, null, ReviewThreadStatus.Active,
                [new(_Source.User.Id, "bot", true, pending.Progress.SummaryBody!, DateTimeOffset.UtcNow)]));
        }
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        Assert.Empty(_Source.Replies); Assert.Equal(reply ? 1 : 0, _Source.GeneralComments.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_reservation_CAS_cannot_clear_a_competing_attempt(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Store.BeforeSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (!state.PlanFrozen || (reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted)
                : state.Progress.SummaryBody is null || state.Progress.SummaryAttempted)) return;
            _Store.BeforeSourceAdvanced = null;
            var progress = reply ? state.Progress with { Deliveries = [state.Progress.Deliveries[0] with
                { ReplyAttempted = true, ReplyAttemptRevision = state.Revision + 1 }] }
                : state.Progress with { SummaryAttempted = true, SummaryAttemptRevision = state.Revision + 1 };
            _Store.AdvanceSourcePublicationAsync(ctx.RunId, state.Revision, progress, ct).GetAwaiter().GetResult();
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.Progress.SummaryNotAttempted); Assert.False(pending.Progress.SourceSuperseded);
        Assert.All(pending.Progress.Deliveries, d => Assert.False(d.ReplyNotAttempted));
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        Assert.Empty(_Source.Replies); Assert.Empty(_Source.GeneralComments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invisible_host_exception_stays_unknown_until_exact_evidence(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Source.RetainPublicationEvidence = false;
        if (reply) _Source.AfterReply = (_, _) => throw new IOException("host response lost");
        else _Source.AfterPost = () => throw new IOException("host response lost");
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        _Source.AfterReply = null; _Source.AfterPost = null;
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.IsComplete); Assert.False(pending.Progress.SourceSuperseded);
        Assert.Empty(_Source.StatusChanges);
        Assert.Equal(reply ? 1 : 0, _Source.Replies.Count); Assert.Equal(reply ? 0 : 1, _Source.GeneralComments.Count);
        if (reply) _Source.Threads[0] = _Source.Threads[0] with { Comments = [.. _Source.Threads[0].Comments,
            new(_Source.User.Id, "bot", true, pending.Snapshot.Writes[0].Body!, DateTimeOffset.UtcNow)] };
        else _Source.Threads.Add(new(99, null, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, pending.Progress.SummaryBody!, DateTimeOffset.UtcNow)]));
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        Assert.Equal(reply ? 1 : 0, _Source.Replies.Count); Assert.Single(_Source.GeneralComments);
    }

    [Fact]
    public async Task Status_read_failure_after_reply_receipt_repairs_without_reposting()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: true);
        _Source.BeforeGetThreads = () =>
        {
            if (_Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!.Progress.Deliveries[0].ReplyDelivered)
                throw new IOException("status read failed");
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        Assert.Single(_Source.Replies); Assert.Empty(_Source.StatusChanges);
        _Source.BeforeGetThreads = null;
        await Stage.ExecuteAsync(ctx, ct); await Stage.ExecuteAsync(ctx, ct);
        Assert.Single(_Source.Replies); Assert.Single(_Source.GeneralComments);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Lost_reservation_response_cannot_retire_another_owners_unknown_attempt(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (!(reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted) : state.Progress.SummaryAttempted)) return;
            _Store.AfterSourceAdvanced = null;
            // Another owner advances after the reservation committed but before its response arrives.
            _Store.AdvanceSourcePublicationAsync(ctx.RunId, state.Revision, state.Progress, ct).GetAwaiter().GetResult();
            throw new IOException("reservation response lost");
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.Progress.SourceSuperseded);
        Assert.False(pending.Progress.SummaryNotAttempted);
        Assert.All(pending.Progress.Deliveries, d => { Assert.False(d.ReplySuperseded); Assert.False(d.ReplyNotAttempted); });
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        Assert.Empty(_Source.Replies); Assert.Empty(_Source.GeneralComments); Assert.Empty(_Source.StatusChanges);
        Assert.False((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Guard_loss_before_reservation_does_not_invent_an_attempt_or_no_call(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        var held = true; ctx.PublishGuard = () => held;
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (reply ? state.PlanFrozen : state.Progress.SummaryBody is not null) held = false;
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.False(pending.Progress.SummaryAttempted); Assert.False(pending.Progress.SummaryNotAttempted);
        Assert.All(pending.Progress.Deliveries, d => { Assert.False(d.ReplyAttempted); Assert.False(d.ReplyNotAttempted); });
        _Store.AfterSourceAdvanced = null; held = true;
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated_known_uncalled_retries_keep_new_reservations_then_real_head_drift_can_supersede(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        var held = true; ctx.PublishGuard = () => held;
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted && !d.ReplyNotAttempted)
                : state.Progress.SummaryAttempted && !state.Progress.SummaryNotAttempted) held = false;
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var first = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        held = true;
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        var second = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True((reply ? second.Progress.Deliveries[0].ReplyAttemptRevision : second.Progress.SummaryAttemptRevision)
            > (reply ? first.Progress.Deliveries[0].ReplyAttemptRevision : first.Progress.SummaryAttemptRevision));
        _Store.AfterSourceAdvanced = null; held = true;
        _Source.Pr = _Source.Pr with { SourceCommitSha = "new" };
        await Stage.ExecuteAsync(ctx, ct);
        var terminal = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.True(terminal.IsComplete); Assert.True(terminal.Progress.SourceSuperseded);
        Assert.Empty(_Source.Replies); Assert.Empty(_Source.GeneralComments); Assert.Empty(_Source.StatusChanges);
        Assert.False((await _Store.GetRunAsync(ctx.RunId, ct))!.Success);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Known_prewrite_guard_loss_does_not_leave_an_unknown_summary_or_reply_forever(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        var held = true; ctx.PublishGuard = () => held;
        _Store.AfterSourceAdvanced = () =>
        {
            var state = _Store.GetSourcePublicationAsync(ctx.RunId, ct).GetAwaiter().GetResult()!;
            if (reply ? state.Progress.Deliveries.Any(d => d.ReplyAttempted) : state.Progress.SummaryAttempted) held = false;
        };
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, ct)));
        _Store.AfterSourceAdvanced = null; held = true;
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        Assert.Equal(reply ? 1 : 0, _Source.Replies.Count);
        Assert.Single(_Source.GeneralComments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Positive_host_receipts_are_audited_independently_of_cancelled_execution_and_lost_guard(bool reply)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("empty", triage: reply);
        using var run = new CancellationTokenSource(); var held = true; ctx.PublishGuard = () => held;
        _Source.RetainPublicationEvidence = false;
        void Disconnect() { held = false; run.Cancel(); }
        if (reply) _Source.AfterReply = (_, _) => Disconnect(); else _Source.AfterPost = Disconnect;
        Assert.NotNull(await Record.ExceptionAsync(() => Stage.ExecuteAsync(ctx, run.Token)));
        var pending = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        if (reply) Assert.True(pending.Progress.Deliveries.Single().ReplyDelivered);
        else Assert.NotNull(pending.Progress.SummaryThreadId);
        _Source.AfterReply = null; _Source.AfterPost = null; held = true;
        await Stage.ExecuteAsync(ctx, ct);
        Assert.True((await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!.IsComplete);
        Assert.Single(_Source.GeneralComments);
        Assert.Equal(reply ? 1 : 0, _Source.Replies.Count);
    }

    [Fact]
    public async Task Public_plain_publisher_also_requires_fulfilled_source_and_independent_marker_for_new_effects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ctx = await Seed("unverified");
        await Stage.ExecuteAsync(ctx, ct);
        var run = (await _Store.GetRunAsync(ctx.RunId, ct))!; var id = run.FindingObservations![0].Id.ToString("N");
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(ctx.RunId, id, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1), 0, ct);
        var publisher = new FindingPublisher(_Store, _Source, _Store, _Chat);
        var blocked = await publisher.PublishAsync(ctx.RunId, run.HeadSha, [new(id, 1)], () => true, false, ct);
        Assert.False(blocked.Accepted); Assert.Equal("run-not-publishable", blocked.ErrorCode); Assert.Empty(_Source.PostedFindings);
        await _Store.FinalizeExecutionAsync(ctx.RunId, DateTimeOffset.UtcNow, ct);
        _Source.Threads.Clear();
        Assert.True((await publisher.PublishAsync(ctx.RunId, run.HeadSha, [new(id, 1)], () => true, false, ct)).Accepted);
        Assert.Single(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_persistence_stage_atomically_bootstraps_original_data_and_preserves_unselected_command_watermark(bool automaticFixes)
    {
        var ct = TestContext.Current.CancellationToken;
        var at = DateTimeOffset.UtcNow;
        _Source.Threads = [new(7, "human", ReviewThreadStatus.Active,
            [new(_Source.Pr.CreatorId, "creator", false, "/fixit", at)], new("a.cs", 1, 1))];
        using var ctx = new ReviewContext(_Pr, at.AddMinutes(-1)) { PublishGuard = () => true,
            Fetch = new() { PullRequest = _Source.Pr, CurrentUser = _Source.User, Threads = _Source.Threads },
            Reasoning = new() { Result = new() { Narrative = new() { ReviewSummary = "Original" }, Findings = [], Uncertainties = [] } } };
        await new BeginRunStage(_Store).ExecuteAsync(ctx, ct);
        var request = new SourcePublicationRequest(RunKind.Review, "Manual", false, 8, at, null, [], [], automaticFixes);
        var persist = new PersistRunStage(_Store, sourceRequest: request);
        await persist.ExecuteAsync(ctx, ct);
        var envelope = (await _Store.GetSourcePublicationAsync(ctx.RunId, ct))!;
        Assert.Equal(at.AddTicks(-1), envelope.Snapshot.Run.LastObservedCommentAt);
        Assert.Single(envelope.Snapshot.Request!.Commands);
        Assert.Empty(envelope.Snapshot.Writes); // no mutation of a human-owned root
        await persist.ExecuteAsync(ctx, ct);
        Assert.Equal(JsonSerializer.Serialize(envelope), JsonSerializer.Serialize(ctx.SourcePublication));
    }
}

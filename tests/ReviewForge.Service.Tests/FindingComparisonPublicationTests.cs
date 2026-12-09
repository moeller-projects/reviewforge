using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingComparisonPublicationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FakeFindingStore _Store = new();
    private readonly FakePullRequestSource _Source = new();
    private readonly ScriptedChatClient _Chat = new();
    private readonly DraftReviewService _Drafts;
    private readonly RunSubmissionService _Runs;
    private readonly InFlightClaims _Claims = new();

    public FindingComparisonPublicationTests()
    {
        var claims = _Claims;
        _Runs = new(new InMemoryReviewQueue(), new RunTracker(), claims, _Store, TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
        _Drafts = new(_Store, _Source, claims, _Runs, _Store, Options.Create(new ReviewOptions()),
            new FakeChatClientFactory(_Chat));
    }

    private async Task<(ReviewRun Run, string Id)> Draft(bool captured = true)
    {
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Crash", Severity = "high", Category = "bug", Description = "Missing null guard", Anchor = new("a.cs", 3, 3) };
        var observation = FindingEvidence.Model(finding);
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("org", "project", "repo", 1), "head-sha", ReviewKind.Full, now.AddMinutes(-1), now, true,
            [new("key", "bug", "high", "Crash", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, JsonOptions))],
            Pipeline: nameof(RunKind.ReviewDraft), FindingObservations: captured ? [observation] : null);
        await _Store.SaveRunAsync(run, TestContext.Current.CancellationToken);
        var id = captured ? observation.Id.ToString("N") : "key";
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Approved, null, "header-key", now, 1), 0, TestContext.Current.CancellationToken);
        return (run, id);
    }

    private void Discussion() => _Source.Threads = [new(7, null, ReviewThreadStatus.Active,
        [new("human", "Colleague", false, "Missing null guard", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))];
    private void Verdict(string status) => _Chat.Reset(ScriptedChatClient.Text(JsonSerializer.Serialize(new
        { key = "key", status, threadIds = status == "NoMatch" ? Array.Empty<int>() : new[] { 7 }, reason = "Same underlying defect" })));

    [Theory]
    [InlineData("Duplicate")]
    [InlineData("NoMatch")]
    [InlineData("Uncertain")]
    public async Task Comparison_accepts_findings_and_returns_updated_results_without_a_pipeline_context(string status)
    {
        var (run, _) = await Draft();
        var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)!;
        Discussion(); Verdict(status);
        var result = await _Drafts.CompareAsync(run.Pr, run.HeadSha, [finding], TestContext.Current.CancellationToken);
        var updated = Assert.Single(result.Findings);
        Assert.Equal(Enum.Parse<FindingComparisonStatus>(status), updated.Comparison!.Status);
        Assert.Equal(finding.DedupeKey, updated.DedupeKey);
        Assert.Equal(finding.Description, updated.Description);
        Assert.NotSame(finding, updated);
        Assert.Null(finding.Comparison);
        Assert.Same(_Source.Threads, result.Threads);
        Assert.Null(JsonSerializer.Deserialize<RichFinding>(_Store.Runs[0].Findings[0].FindingJson!, JsonOptions)!.Comparison);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Comparison_failure_does_not_partially_update_the_input_findings()
    {
        var (run, _) = await Draft();
        var first = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)!;
        var second = first with { DedupeKey = "second" };
        Discussion(); Verdict("Duplicate");
        _Chat.ThrowOnResponse = new IOException("second response failed");
        _Chat.ThrowOnResponseAfterCalls = 1;
        await Assert.ThrowsAsync<IOException>(() => _Drafts.CompareAsync(run.Pr, run.HeadSha, [first, second], TestContext.Current.CancellationToken));
        Assert.Null(first.Comparison);
        Assert.Null(second.Comparison);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Explicit_comparison_refreshes_metadata_without_approving_or_publishing()
    {
        var (run, id) = await Draft();
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Pending,
            null, "header-key", DateTimeOffset.UtcNow, 2), 1, TestContext.Current.CancellationToken);
        Discussion();
        Verdict("Duplicate");
        var result = await _Drafts.CompareAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken);
        Assert.True(result.Accepted);
        Assert.Equal(1, result.ComparedCount);
        Assert.Equal(FindingComparisonStatus.Duplicate, Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.Status);
        Assert.False(_Store.Runs[0].Findings[0].Published);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        var decision = Assert.Single(await _Store.GetFindingDecisionsAsync(run.Id, TestContext.Current.CancellationToken));
        Assert.Equal(2, decision.Version);
        Assert.Equal(FindingDecisionState.Pending, decision.State);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
        _Source.Threads[0] = _Source.Threads[0] with { Status = ReviewThreadStatus.Closed };
        Assert.True((await _Drafts.CompareAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        Assert.Equal(FindingComparisonStatus.NoMatch, Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.Status);
    }

    [Theory]
    [InlineData("request-head", "head-changed")]
    [InlineData("source-head", "head-changed")]
    [InlineData("changed-during-comparison", "head-changed")]
    [InlineData("provider", "comparison-unavailable")]
    [InlineData("storage", "comparison-unavailable")]
    [InlineData("ordinary", "run-not-publishable")]
    [InlineData("failed", "run-not-publishable")]
    [InlineData("missing", "run-not-found")]
    [InlineData("gone", "run-not-found")]
    [InlineData("lookup", "comparison-unavailable")]
    [InlineData("busy", "busy")]
    [InlineData("invalid-head", "invalid-head")]
    public async Task Explicit_comparison_reports_guard_and_provider_failures_without_host_writes(string scenario, string code)
    {
        var (run, _) = await Draft();
        Discussion(); Verdict("Duplicate");
        if (scenario == "source-head") _Source.Pr = _Source.Pr with { SourceCommitSha = "changed" };
        if (scenario == "changed-during-comparison")
        {
            var reads = 0;
            _Source.BeforeGetPullRequest = () => { if (++reads == 2) _Source.Pr = _Source.Pr with { SourceCommitSha = "changed" }; };
        }
        if (scenario == "provider") _Chat.ThrowOnResponse = new IOException("private provider details");
        if (scenario == "storage") _Store.ThrowOnComparisonSave = new IOException("private storage details");
        if (scenario == "ordinary") _Store.Runs[0] = run with { Pipeline = nameof(RunKind.Review) };
        if (scenario == "failed") _Store.Runs[0] = run with { Success = false };
        if (scenario == "lookup") _Store.BeforeGetRun = _ => throw new IOException("private lookup failure");
        if (scenario == "busy") Assert.True(_Claims.TryClaim(run.Pr, Guid.NewGuid(), out _));
        if (scenario == "gone")
        {
            var reads = 0;
            _Store.BeforeGetRun = _ => { if (++reads == 2) _Store.Runs.Clear(); };
        }
        var result = await _Drafts.CompareAsync(scenario == "missing" ? Guid.NewGuid() : run.Id,
            new(scenario == "invalid-head" ? "" : scenario == "request-head" ? "wrong" : run.HeadSha), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Equal(code, result.ErrorCode);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Explicit_comparison_does_not_rewrite_ambiguous_publication_intents()
    {
        var (run, _) = await Draft();
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
        OwnDiscussion();
        var result = await _Drafts.CompareAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken);
        Assert.True(result.Accepted);
        Assert.Equal(0, result.ComparedCount);
        Assert.Equal(0, _Chat.Calls);
        Assert.Null(JsonSerializer.Deserialize<RichFinding>(_Store.Runs[0].Findings[0].FindingJson!, JsonOptions)!.Comparison);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Publication_rechecks_persists_and_explains_suppression_then_clears_it_when_discussion_closes(bool captured)
    {
        var (run, id) = await Draft(captured);
        Discussion();
        Verdict("Duplicate");
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        var result = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        if (!captured)
        {
            Assert.False(result.Accepted);
            Assert.Equal("ineligible-finding", result.ErrorCode);
            Assert.Empty(_Source.PostedFindings);
            Assert.Empty(_Source.Replies);
            return;
        }
        Assert.True(result.Accepted);
        var outcome = Assert.Single(result.Findings);
        Assert.Equal(PublishFindingStatus.SuppressedDuplicate, outcome.Status);
        Assert.Equal([7], outcome.Comparison!.ThreadIds);
        Assert.Empty(_Source.PostedFindings);
        var saved = Assert.Single(_Store.Runs);
        Assert.False(saved.Findings[0].Published);
        Assert.False(saved.Findings[0].PublicationAttempted);
        var queried = Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings);
        Assert.Equal(FindingComparisonStatus.Duplicate, queried.Comparison!.Status);
        var details = await new RunDetailsService(_Runs, _Store, _Store).GetAsync(run.Id, TestContext.Current.CancellationToken);
        Assert.Equal(FindingComparisonStatus.Duplicate, Assert.Single(details!.Findings).Comparison!.Status);
        Assert.False(details.Findings[0].Published);
        _Source.Threads[0] = _Source.Threads[0] with { Status = ReviewThreadStatus.Closed };
        var retry = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(retry.Findings).Status);
        Assert.Single(_Source.PostedFindings);
        Assert.Equal(FindingComparisonStatus.NoMatch, Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.Status);
    }

    [Theory]
    [InlineData("closed", false)]
    [InlineData("missing", false)]
    [InlineData("owner", false)]
    [InlineData("root", false)]
    [InlineData("anchor", false)]
    [InlineData("status", false)]
    [InlineData("closed", true)]
    [InlineData("missing", true)]
    [InlineData("owner", true)]
    [InlineData("root", true)]
    [InlineData("anchor", true)]
    [InlineData("status", true)]
    public async Task Frozen_update_never_substitutes_a_competing_same_key_target(string drift, bool afterIntent)
    {
        var (run, id) = await Draft();
        OwnDiscussion(); Verdict("NoMatch");
        var original = _Source.Threads[0];
        void ChangeTarget()
        {
            var changed = drift switch
            {
                "closed" => original with { Status = ReviewThreadStatus.Closed },
                "status" => original with { Status = ReviewThreadStatus.Pending },
                "owner" => original with { Comments = [original.Comments[0] with { AuthorId = "other" }] },
                "root" => original with { Comments = [original.Comments[0] with { Text = "changed" }] },
                "anchor" => original with { Anchor = new("b.cs", 8, 8) },
                _ => original,
            };
            _Source.Threads = drift == "missing" ? [original with { Id = 99 }]
                : [changed, original with { Id = 99 }];
        }
        if (afterIntent) _Store.AfterFindingIntentCreated = ChangeTarget;
        else _Store.AfterFindingPublicationAttempted = (_, _, attempted) => { if (attempted) ChangeTarget(); };
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.Equal("target-changed", _Store.Runs[0].Findings[0].PublicationRetiredReason);
        var reconciled = await _Drafts.ReconcileSelectedAsync(run.Id, new([id]), TestContext.Current.CancellationToken);
        Assert.Equal("publication-retired", reconciled.ErrorCode);
        Assert.Equal(1, reconciled.NotAttemptedCount);
        _Source.Threads = [original];
        var retry = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal("publication-retired", retry.ErrorCode);
        Assert.Empty(_Source.Replies);
    }

    [Fact]
    public async Task New_root_attempt_cannot_reconcile_a_marker_only_reply_on_an_old_thread()
    {
        var (run, id) = await Draft();
        _Source.AfterPost = () => throw new IOException("accepted but disconnected");
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single((await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken)).Findings).Status);
        var posted = Assert.Single(_Source.PostedFindings);
        OwnDiscussion();
        _Source.Threads[0] = _Source.Threads[0] with { Comments = [.. _Source.Threads[0].Comments,
            new(_Source.User.Id, "ReviewForge", true, posted.Finding.PublicationMarker!, DateTimeOffset.UtcNow)] };
        var retry = await _Drafts.ReconcileSelectedAsync(run.Id, new([id]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single(retry.Findings).Status);
        Assert.Single(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Frozen_actual_body_survives_display_policy_changes_and_old_head_reconciliation(bool update)
    {
        var (run, id) = await Draft();
        var payload = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)! with { Suggestion = "Use a null guard" };
        var observation = FindingEvidence.Model(payload) with { Id = run.FindingObservations![0].Id };
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(payload, JsonOptions) }], FindingObservations = [observation] };
        if (update) { OwnDiscussion(); Verdict("NoMatch"); }
        var withoutSuggestion = new DraftReviewService(_Store, _Source, _Claims, _Runs, _Store,
            Options.Create(new ReviewOptions { IncludeSuggestedFix = false }), new FakeChatClientFactory(_Chat));
        // Losing the guard alone is not drift proof: keep the frozen display policy for a safe retry.
        _Store.AfterFindingIntentCreated = () => _Claims.Release(run.Pr, _Claims.Snapshot()[run.Pr]);
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        Assert.False((await withoutSuggestion.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken)).Accepted);
        var frozen = _Store.Runs[0].Findings[0].PublicationIntent!;
        Assert.DoesNotContain("Use a null guard", frozen.Target.NewBody);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        _Source.Pr = _Source.Pr with { SourceCommitSha = run.HeadSha };
        _Store.AfterFindingIntentCreated = null;
        _Source.AfterPost = () => throw new IOException("disconnected");
        _Source.AfterReply = (_, _) => throw new IOException("disconnected");
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single((await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken)).Findings).Status);
        var actual = update ? Assert.Single(_Source.Replies).Text : Assert.Single(_Source.PostedFindingBodies);
        Assert.Equal(update ? frozen.Target.UpdateBody : frozen.Target.NewBody, actual);
        Assert.DoesNotContain("Use a null guard", actual);
        // Retry with invisible evidence never repeats the call, even after a later human rejection.
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Rejected,
            "Not needed", "header-key", DateTimeOffset.UtcNow, 2), 1, TestContext.Current.CancellationToken);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single((await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken)).Findings).Status);
        if (update) _Source.Threads[0] = _Source.Threads[0] with { Comments = [.. _Source.Threads[0].Comments,
            new(_Source.User.Id, "ReviewForge", true, actual, DateTimeOffset.UtcNow), new("human", "Reviewer", false, "later", DateTimeOffset.UtcNow)] };
        else _Source.Threads.Add(new(80, "key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "ReviewForge", true, actual, DateTimeOffset.UtcNow)], frozen.Target.NewAnchor));
        Assert.Equal(PublishFindingStatus.AlreadyPosted, Assert.Single((await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken)).Findings).Status);
        Assert.Equal(!update, _Store.Runs[0].FindingObservations![0].NewlyPosted);
        Assert.Same(frozen, _Store.Runs[0].Findings[0].PublicationIntent);
    }

    [Theory]
    [InlineData("head")]
    [InlineData("target")]
    [InlineData("claim")]
    [InlineData("duplicate-drift")]
    [InlineData("duplicate-copy")]
    public async Task Metadata_awaits_keep_current_head_claim_and_original_target_facts(string drift)
    {
        var (run, id) = await Draft();
        OwnDiscussion(); Verdict(drift.StartsWith("duplicate", StringComparison.Ordinal) ? "Duplicate" : "NoMatch");
        var original = _Source.Threads[0];
        _Store.AfterFindingComparisonsSave = () =>
        {
            if (drift == "head") _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
            if (drift == "claim") _Claims.Release(run.Pr, _Claims.Snapshot()[run.Pr]);
            if (drift is "target" or "duplicate-drift") _Source.Threads = [original with { Status = ReviewThreadStatus.Closed }, original with { Id = 99 }];
            if (drift == "duplicate-copy") _Source.Threads = [original with { Comments = original.Comments.Select(c => c with { }).ToArray() }];
        };
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(drift == "duplicate-copy", result.Accepted);
        if (drift == "duplicate-copy") Assert.Equal(PublishFindingStatus.SuppressedDuplicate, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
    }

    [Fact]
    public async Task Decision_change_during_intent_save_blocks_write_and_new_version_can_retry_same_intent()
    {
        var (run, id) = await Draft();
        _Store.AfterFindingIntentCreated = () => _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 2), 1, CancellationToken.None).GetAwaiter().GetResult();
        var first = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal("approval-conflict", first.ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        var intent = _Store.Runs[0].Findings[0].PublicationIntent;
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        var retry = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 2)]), TestContext.Current.CancellationToken);
        Assert.Equal(1, retry.PostedCount);
        Assert.Same(intent, _Store.Runs[0].Findings[0].PublicationIntent);
    }

    private void OwnDiscussion()
    {
        Discussion();
        _Source.Threads[0] = _Source.Threads[0] with { DedupeKey = "key", Comments =
            [new(_Source.User.Id, "ReviewForge", true, CommentFormatter.WithBotPreamble("Earlier narrower finding"), DateTimeOffset.UtcNow)] };
    }

    [Theory]
    [InlineData("NoMatch", true)]
    [InlineData("Uncertain", true)]
    [InlineData("NoMatch", false)]
    [InlineData("Duplicate", true)]
    public async Task Same_key_obeys_semantic_verdict_instead_of_claiming_the_old_thread_is_this_publication(string status, bool captured)
    {
        var (run, id) = await Draft(captured);
        OwnDiscussion();
        Verdict(status);
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        var result = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        var outcome = Assert.Single(result.Findings);
        Assert.Empty(_Source.PostedFindings);
        var saved = _Store.Runs[0].Findings[0];
        if (!captured)
        {
            Assert.False(result.Accepted);
            Assert.Equal(PublishFindingStatus.NotAttempted, outcome.Status);
            Assert.Empty(_Source.Replies);
            Assert.False(saved.PublicationAttempted);
            return;
        }
        if (status == "Duplicate")
        {
            Assert.Equal(PublishFindingStatus.SuppressedDuplicate, outcome.Status);
            Assert.Empty(_Source.Replies);
            Assert.False(saved.Published);
            Assert.False(saved.PublicationAttempted);
            return;
        }
        Assert.Equal(PublishFindingStatus.Posted, outcome.Status);
        Assert.Equal(7, outcome.ThreadId);
        var reply = Assert.Single(_Source.Replies);
        Assert.Contains("Missing null guard", reply.Text);
        Assert.Contains("a.cs:3", reply.Text);
        Assert.True(saved.Published);
        Assert.False(_Store.Runs[0].FindingObservations?.Single().NewlyPosted ?? false);
        var retry = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.AlreadyPosted, Assert.Single(retry.Findings).Status);
        Assert.Single(_Source.Replies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ambiguous_update_requires_the_actual_bot_comment_not_just_the_old_thread(bool observed)
    {
        var (run, id) = await Draft();
        OwnDiscussion();
        Verdict("NoMatch");
        _Source.AfterReply = (threadId, text) =>
        {
            if (observed)
                _Source.Threads[0] = _Source.Threads[0] with { Comments = [.. _Source.Threads[0].Comments,
                    new(_Source.User.Id, "ReviewForge", true, text, DateTimeOffset.UtcNow),
                    new("human", "Reviewer", false, "A later human reply", DateTimeOffset.UtcNow)] };
            throw new IOException("Reply outcome is ambiguous");
        };
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        var first = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single(first.Findings).Status);
        Assert.True(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.False(_Store.Runs[0].Findings[0].Published);
        var retry = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
        Assert.Equal(observed ? PublishFindingStatus.AlreadyPosted : PublishFindingStatus.Unknown, Assert.Single(retry.Findings).Status);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "new-head" };
        var reconciled = await _Drafts.ReconcileSelectedAsync(run.Id, new([id]), TestContext.Current.CancellationToken);
        Assert.Equal(observed ? PublishFindingStatus.AlreadyPosted : PublishFindingStatus.Unknown, Assert.Single(reconciled.Findings).Status);
        Assert.Single(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pre_comparison_intents_keep_the_legacy_creation_reconciliation_protocol(bool reconcile)
    {
        var (run, id) = await Draft();
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
        OwnDiscussion();
        if (reconcile) _Source.Threads[0] = _Source.Threads[0] with { Status = ReviewThreadStatus.Closed };
        var result = reconcile
            ? await _Drafts.ReconcileSelectedAsync(run.Id, new([id]), TestContext.Current.CancellationToken)
            : await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.AlreadyPosted, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Legacy_publish_all_rereads_intents_under_its_claim_before_deciding_to_write()
    {
        var (run, _) = await Draft();
        await _Store.SaveFindingComparisonsAsync(run.Id, run.HeadSha,
            new Dictionary<string, FindingComparison> { ["key"] = new(run.HeadSha, FindingComparisonStatus.NoMatch, [], "New impact", DateTimeOffset.UtcNow) },
            TestContext.Current.CancellationToken);
        var pending = _Store.Runs[0] with { Findings = [_Store.Runs[0].Findings[0] with { PublicationAttempted = true }] };
        var reads = 0;
        _Store.BeforeGetRun = _ => { if (++reads == 2) _Store.Runs[0] = pending; };
        OwnDiscussion();
        Verdict("NoMatch");
        var result = await _Drafts.PublishAsync(run.Id, null, TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Same_key_human_thread_is_not_an_update_target_or_proof_of_publication()
    {
        var (run, id) = await Draft();
        Discussion();
        _Source.Threads[0] = _Source.Threads[0] with { DedupeKey = "key" };
        Verdict("NoMatch");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
    }

    [Fact]
    public async Task Mcp_exposes_per_finding_suppression_instead_of_an_unexplained_zero_count()
    {
        var (run, _) = await Draft();
        Discussion();
        Verdict("Duplicate");
        var tools = new ReviewForgeMcpTools(_Runs, _Source, Options.Create(new ResolveOptions()), Options.Create(new VerifyFindingsOptions { Enabled = true }), _Drafts);
        var result = await tools.PublishReviewFindings(run.Id, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Accepted);
        Assert.Equal(0, result.PublishedCount);
        Assert.Equal(PublishFindingStatus.SuppressedDuplicate, Assert.Single(result.Findings).Status);
        Assert.Equal(FindingComparisonStatus.Duplicate, Assert.Single((await tools.GetReviewFindings(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Comparison_or_assessment_storage_failure_stops_before_any_publication_intent(bool storage)
    {
        var (run, id) = await Draft();
        Discussion();
        if (storage) { Verdict("Duplicate"); _Store.ThrowOnComparisonSave = new InvalidOperationException("private failure"); }
        else _Chat.ThrowOnResponse = new TimeoutException("private provider failure");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Equal("comparison-unavailable", result.ErrorCode);
        Assert.Equal(PublishFindingStatus.NotAttempted, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
    }

    [Fact]
    public async Task Closed_exact_key_threads_do_not_suppress_a_new_draft_finding()
    {
        var (run, id) = await Draft();
        Discussion();
        _Source.Threads[0] = _Source.Threads[0] with { Status = ReviewThreadStatus.Closed, DedupeKey = "key" };
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
    }

    [Fact]
    public async Task Revision_comparison_preserves_case_insensitive_host_head_guards()
    {
        var (run, id) = await Draft();
        _Source.Pr = _Source.Pr with { SourceCommitSha = run.HeadSha.ToUpperInvariant() };
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
        Assert.Equal(run.HeadSha, Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.HeadSha);
    }

    [Fact]
    public async Task Uncertain_overlap_remains_publishable()
    {
        var (run, id) = await Draft();
        Discussion();
        Verdict("Uncertain");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
    }
}

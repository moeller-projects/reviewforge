using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed partial class DraftReviewServiceTests
{
    private static readonly PrKey Key = new("org", "project", "repo", 1);
    private readonly FakeFindingStore _Store = new();
    private readonly FakePullRequestSource _Source = new();
    private readonly InFlightClaims _Claims = new();
    private readonly InMemoryReviewQueue _Queue = new();
    private readonly RunTracker _Tracker = new();
    private readonly ScriptedChatClient _Chat = new();
    private readonly DraftReviewService _Service;

    public DraftReviewServiceTests()
    {
        var runs = new RunSubmissionService(_Queue, _Tracker, _Claims, _Store,
            TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
        _Service = new DraftReviewService(_Store, _Source, _Claims, runs, _Store, Options.Create(new ReviewOptions()), new FakeChatClientFactory(_Chat));
    }

    private ReviewThread ObservedThread(int threadId, ReviewRun run, string key)
    {
        var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings.Single(f => f.DedupeKey == key).FindingJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        finding.PublicationMarker = FindingPublication.Marker(run.Id, run.HeadSha, finding);
        return new(threadId, key, ReviewThreadStatus.Active,
            [new(_Source.User.Id, "ReviewForge", true, CommentFormatter.FormatFinding(finding), DateTimeOffset.UtcNow)],
            finding.Anchor is { } anchor && !finding.AnchorDowngraded ? new(anchor.FilePath, anchor.StartLine, anchor.EndLine) : null);
    }

    [Fact]
    public async Task Query_returns_full_findings_only_for_successful_completed_drafts()
    {
        var run = Draft([Finding("key-1")]);
        _Store.Runs.Add(run);

        var result = await _Service.GetFindingsAsync(run.Id, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("head-sha", result.ReviewedHeadSha);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("key-1", finding.FindingId);
        Assert.Equal("description", finding.Description);
        Assert.Equal("src/file.cs", finding.Anchor!.FilePath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_preserves_likelihood_without_changing_publication_eligibility(bool captured)
    {
        var row = Finding("key-1");
        var observation = VerifiedObservation(row) with
        {
            Likelihood = FindingLikelihood.Theoretical,
            Trigger = "No caller found.",
        };
        var run = Draft([row]) with { FindingObservations = captured ? [observation] : null };
        _Store.Runs.Add(run);
        var result = await _Service.GetFindingsAsync(run.Id, CancellationToken.None);
        Assert.True(result.Success);
        if (captured)
        {
            var finding = Assert.Single(result.Findings);
            Assert.Equal(FindingLikelihood.Theoretical, finding.Likelihood);
            Assert.Equal("No caller found.", finding.Trigger);
        }
        else Assert.Empty(result.Findings);
        Assert.Equal(captured, Assert.Single(FindingDecisionService.ResolveFindings(run)).PublicationEligible);
    }

    [Fact]
    public async Task Query_rejects_unknown_non_review_running_and_failed_runs()
    {
        Assert.False((await _Service.GetFindingsAsync(Guid.NewGuid(), CancellationToken.None)).Success);
        var ordinary = Draft([]) with {Pipeline = nameof(RunKind.Resolve)};
        var running = Draft([]) with {CompletedAt = null};
        var failed = Draft([]) with {Success = false};
        var failedShell = Draft([]) with {CompletedAt = null, Success = false};
        _Store.Runs.AddRange([ordinary, running, failed, failedShell]);
        _Tracker.Set(failedShell.Id, Key, RunState.Failed, kind: RunKind.ReviewDraft);

        Assert.Contains("not a review", (await _Service.GetFindingsAsync(ordinary.Id, CancellationToken.None)).Error);
        Assert.Contains("still running", (await _Service.GetFindingsAsync(running.Id, CancellationToken.None)).Error);
        Assert.Contains("failed", (await _Service.GetFindingsAsync(failed.Id, CancellationToken.None)).Error);
        Assert.Contains("failed", (await _Service.GetFindingsAsync(failedShell.Id, CancellationToken.None)).Error);
    }

    [Fact]
    public async Task Query_uses_run_tracker_for_drafts_not_yet_persisted()
    {
        var runId = Guid.NewGuid();
        var queued = _Queue.TryEnqueue(new ReviewRequest(runId, Key, DateTimeOffset.UtcNow,
            Trigger: EnqueueTrigger.Manual, Kind: RunKind.ReviewDraft));
        Assert.True(queued.Accepted);
        _Tracker.Set(runId, Key, RunState.Queued, kind: RunKind.ReviewDraft);

        var result = await _Service.GetFindingsAsync(runId, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("still running", result.Error);
    }

    [Fact]
    public async Task Publish_rejects_stale_head_before_writing()
    {
        var run = Draft([Finding("key-1")]) with {HeadSha = "old-sha"};
        _Store.Runs.Add(run);

        var result = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Contains("head changed", result.Error);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Publish_rejects_invalid_run_and_selection_before_writing()
    {
        Assert.Contains("unknown run", (await _Service.PublishAsync(Guid.NewGuid(), null, CancellationToken.None)).Error);
        var ordinary = Draft([Finding("key-1")]) with {Pipeline = nameof(RunKind.Resolve)};
        var running = Draft([Finding("key-1")]) with {CompletedAt = null};
        var failed = Draft([Finding("key-1")]) with {Success = false};
        _Store.Runs.AddRange([ordinary, running, failed]);
        Assert.Contains("not a review", (await _Service.PublishAsync(ordinary.Id, null, CancellationToken.None)).Error);
        Assert.Contains("still running", (await _Service.PublishAsync(running.Id, null, CancellationToken.None)).Error);
        Assert.Contains("failed", (await _Service.PublishAsync(failed.Id, null, CancellationToken.None)).Error);

        var draft = Draft([Finding("key-1")]);
        _Store.Runs.Add(draft);
        Assert.Contains("duplicates", (await _Service.PublishAsync(draft.Id, ["key-1", "key-1"], CancellationToken.None)).Error);
        Assert.Contains("do not belong", (await _Service.PublishAsync(draft.Id, ["missing"], CancellationToken.None)).Error);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Publish_rejects_when_pr_is_already_claimed()
    {
        var run = Draft([Finding("key-1")]);
        _Store.Runs.Add(run);
        Assert.True(_Claims.TryClaim(Key, Guid.NewGuid(), out _));

        var result = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.False(result.Accepted);
        Assert.Contains("already in flight", result.Error);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Missing_draft_on_claimed_reread_releases_the_original_pr_claim_without_writing()
    {
        var run = Draft([Finding("one")]);
        _Store.Runs.Add(run);
        var reads = 0;
        _Store.BeforeGetRun = _ => { if (++reads == 2) _Store.Runs.Clear(); };
        var result = await _Service.PublishAsync(run.Id, null, TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
        Assert.True(_Claims.TryClaim(run.Pr, Guid.NewGuid(), out _));
    }

    [Fact]
    public async Task Publish_reconciles_partial_failure_without_reposting_an_ambiguous_finding()
    {
        var run = Draft([Finding("key-1"), Finding("key-2")]);
        _Store.Runs.Add(run);
        foreach (var observation in run.FindingObservations!) await Approve(run, observation.Id.ToString("N"));
        _Source.ThrowOnPostKey = "key-2";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _Service.PublishAsync(run.Id, null, CancellationToken.None));
        Assert.Single(_Source.PostedFindings);

        _Source.ThrowOnPostKey = null;
        var unknown = await _Service.PublishAsync(run.Id, null, CancellationToken.None);
        Assert.False(unknown.Accepted);
        Assert.Equal(0, unknown.PublishedCount);
        Assert.Single(_Source.PostedFindings);
        _Source.Threads.Add(ObservedThread(77, run, "key-2"));
        var retry = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.True(retry.Accepted);
        Assert.Equal(0, retry.PublishedCount);
        Assert.Equal(2, retry.AlreadyPublishedCount);
        Assert.Single(_Source.PostedFindings);
    }

    [Fact]
    public async Task Publish_uses_general_comment_for_downgraded_anchor_without_claiming_an_older_duplicate_was_posted()
    {
        var downgraded = Finding("general-key") with {AnchorDowngraded = true};
        var existing = Finding("existing-key");
        var run = Draft([downgraded, existing]);
        _Store.Runs.Add(run);
        foreach (var observation in run.FindingObservations!) await Approve(run, observation.Id.ToString("N"));
        _Source.Threads.Add(new ReviewThread(77, "existing-key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "ReviewForge", true, "Existing report", DateTimeOffset.UtcNow)]));
        _Chat.Reset(
            ScriptedChatClient.Text("""{"key":"general-key","status":"NoMatch","threadIds":[],"reason":"Different defect"}"""),
            ScriptedChatClient.Text("""{"key":"existing-key","status":"Duplicate","threadIds":[77],"reason":"Already covered"}"""));

        var result = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.Single(_Source.GeneralComments);
        Assert.Equal("general-key", Assert.Single(_Source.GeneralCommentDedupeKeys));
        Assert.Equal(1, result.PublishedCount);
        Assert.Equal(0, result.AlreadyPublishedCount);
        Assert.Equal(PublishFindingStatus.SuppressedDuplicate, result.Findings[1].Status);
        Assert.True(_Store.Runs.Single().Findings[0].Published);
        Assert.NotNull(_Store.Runs.Single().Findings[0].ThreadId);
        var persisted = Assert.Single(_Store.Runs.Single().Findings, f => f.DedupeKey == "existing-key");
        Assert.False(persisted.Published);
        Assert.Null(persisted.ThreadId);
    }

    [Fact]
    public async Task Technician_requires_explicit_unique_known_approved_current_selection()
    {
        var run = Draft([Finding("one"), Finding("two")]);
        _Store.Runs.Add(run);
        async Task<PublishSelectedDraftResult> Publish(PublishSelectedDraftRequest request) =>
            await _Service.PublishSelectedAsync(run.Id, request with
            {
                Selections = request.Selections?.Select(s => s with { FindingId = ObservationId(run, s.FindingId) }).ToArray(),
            }, CancellationToken.None);
        Assert.Equal("selection-required", (await Publish(new("head-sha", null))).ErrorCode);
        Assert.Equal("selection-required", (await Publish(new("head-sha", []))).ErrorCode);
        Assert.Equal("invalid-selection", (await Publish(new("head-sha", [new("one", 1), new("one", 1)]))).ErrorCode);
        Assert.Equal("invalid-selection", (await Publish(new("head-sha", [new("other-run", 1)]))).ErrorCode);
        Assert.Equal("approval-conflict", (await Publish(new("head-sha", [new("one", 1)]))).ErrorCode);
        await Approve(run, "one");
        Assert.Equal("approval-conflict", (await Publish(new("head-sha", [new("one", 2)]))).ErrorCode);
        Assert.Equal("approval-conflict", (await Publish(new("head-sha", [new("one", 1), new("two", 1)]))).ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        Assert.Equal("head-changed", (await Publish(new("old", [new("one", 1)]))).ErrorCode);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "new-head" };
        Assert.Equal("head-changed", (await Publish(new("head-sha", [new("one", 1)]))).ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        _Source.Pr = _Source.Pr with { SourceCommitSha = "head-sha" };
        var posted = await Publish(new("head-sha", [new("one", 1)]));
        Assert.True(posted.Accepted);
        Assert.Equal(1, posted.PostedCount);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(posted.Findings).Status);
        Assert.Equal("one", Assert.Single(_Source.PostedFindings).Finding.DedupeKey);
        Assert.Equal(1, (await Publish(new("head-sha", [new("one", 1)]))).AlreadyPostedCount);
    }

    [Fact]
    public async Task Technician_observation_mapping_cannot_override_technical_rejection()
    {
        var f = Finding("one");
        var observation = FindingObservation.Create(f) with { Validation = FindingValidationStatus.Rejected };
        var run = Draft([f]) with { FindingObservations = [observation] };
        _Store.Runs.Add(run);
        var id = observation.Id.ToString("N");
        await Approve(run, id);
        var result = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
        Assert.Equal("ineligible-finding", result.ErrorCode);
        Assert.Equal(PublishFindingStatus.NotAttempted, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(FindingVerificationStatus.Failed)]
    [InlineData(FindingVerificationStatus.Rejected)]
    public async Task Neither_publication_endpoint_can_publish_failed_or_rejected_findings_even_after_approval(FindingVerificationStatus verification)
    {
        var finding = Finding("one");
        var observation = FindingObservation.Create(finding) with
        {
            Validation = FindingValidationStatus.Accepted, Verification = verification,
        };
        var run = Draft([finding]) with { FindingObservations = [observation] };
        _Store.Runs.Add(run);
        var id = observation.Id.ToString("N");
        await Approve(run, id);

        var selected = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
        Assert.Equal("ineligible-finding", selected.ErrorCode);
        Assert.False((await _Service.PublishAsync(run.Id, ["one"], CancellationToken.None)).Accepted);
        var all = await _Service.PublishAsync(run.Id, null, CancellationToken.None);
        Assert.True(all.Accepted);
        Assert.Equal(0, all.PublishedCount);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unverified_finding_requires_human_approval_before_publication(bool legacy)
    {
        var finding = Finding("one");
        var observation = FindingEvidence.Model(finding, FindingVerificationStatus.Unverified) with
        {
            VerificationReason = "insufficient-context", VerificationProvenance = "read-only-verifier/fast",
        };
        var run = Draft([finding]) with { FindingObservations = [observation] };
        _Store.Runs.Add(run);
        var id = observation.Id.ToString("N");

        async Task<bool> Publish() => legacy
            ? (await _Service.PublishAsync(run.Id, ["one"], CancellationToken.None)).Accepted
            : (await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None)).Accepted;

        Assert.False(await Publish());
        Assert.Empty(_Source.PostedFindings);
        await Approve(run, id);
        Assert.True(await Publish());
        Assert.Equal("one", Assert.Single(_Source.PostedFindings).Finding.DedupeKey);
        Assert.Equal(FindingVerificationStatus.Unverified, _Store.Runs.Single().FindingObservations![0].Verification);
    }

    [Theory]
    [InlineData(FindingDecisionState.Pending, "head-sha")]
    [InlineData(FindingDecisionState.Deferred, "head-sha")]
    [InlineData(FindingDecisionState.Rejected, "head-sha")]
    [InlineData(FindingDecisionState.Approved, "old-head")]
    public async Task Legacy_publication_does_not_treat_other_decisions_or_stale_approval_as_approval(FindingDecisionState state, string head)
    {
        var finding = Finding("one");
        var observation = FindingObservation.Create(finding) with { Validation = FindingValidationStatus.Accepted };
        var run = Draft([finding]) with { HeadSha = head, FindingObservations = [observation] };
        _Store.Runs.Add(run);
        Assert.True(await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, observation.Id.ToString("N"),
            head, state, "reason", "dashboard-session", DateTimeOffset.UtcNow, 1), 0, CancellationToken.None));
        _Store.Runs[0] = run with { HeadSha = "head-sha" };

        Assert.False((await _Service.PublishAsync(run.Id, ["one"], CancellationToken.None)).Accepted);
        Assert.Equal(0, (await _Service.PublishAsync(run.Id, null, CancellationToken.None)).PublishedCount);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Publish_all_skips_unverified_findings_until_approved()
    {
        var findings = new[] { Finding("confirmed"), Finding("abstained") };
        var observations = findings.Select(f => FindingEvidence.Model(f,
            f.DedupeKey == "confirmed" ? FindingVerificationStatus.Confirmed : FindingVerificationStatus.Unverified)).ToArray();
        var run = Draft(findings) with { FindingObservations = observations };
        _Store.Runs.Add(run);

        var query = await _Service.GetFindingsAsync(run.Id, CancellationToken.None);
        Assert.True(query.Success);
        Assert.Equal(["confirmed", "abstained"], query.Findings.Select(f => f.FindingId));
        await Approve(run, observations[0].Id.ToString("N"));
        var result = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.Equal(1, result.PublishedCount);
        Assert.Equal("confirmed", Assert.Single(_Source.PostedFindings).Finding.DedupeKey);
        await Approve(run, observations[1].Id.ToString("N"));
        var approved = await _Service.PublishAsync(run.Id, null, CancellationToken.None);
        Assert.True(approved.Accepted);
        Assert.Equal(1, approved.PublishedCount);
        Assert.Equal(1, approved.AlreadyPublishedCount);
        Assert.Equal(["confirmed", "abstained"], _Source.PostedFindings.Select(f => f.Finding.DedupeKey));
    }

    [Fact]
    public async Task Technician_partial_failure_returns_unknown_and_retry_reconciles_without_new_post_count()
    {
        var fs = new[] { Finding("one"), Finding("two"), Finding("three") };
        var os = fs.Select(VerifiedObservation).ToArray();
        var run = Draft(fs) with { FindingObservations = os };
        _Store.Runs.Add(run);
        foreach (var o in os) await Approve(run, o.Id.ToString("N"));
        var request = new PublishSelectedDraftRequest("head-sha", os.Select(o => new PublishFindingSelection(o.Id.ToString("N"), 1)).ToArray());
        _Source.ThrowOnPostKey = "two";
        var result = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.False(result.Accepted);
        Assert.Equal(new[] { PublishFindingStatus.Posted, PublishFindingStatus.Unknown, PublishFindingStatus.NotAttempted }, result.Findings.Select(f => f.Status));
        Assert.Equal("publication-unknown", result.ErrorCode);
        Assert.True(_Store.Runs.Single().FindingObservations![0].NewlyPosted);
        _Source.ThrowOnPostKey = null;
        _Source.Threads.Add(ObservedThread(77, run, "two"));
        _Chat.Reset(ScriptedChatClient.Text("""{"key":"three","status":"NoMatch","threadIds":[],"reason":"Separate remaining finding"}"""));
        var retry = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.True(retry.Accepted, retry.ErrorCode);
        Assert.Equal(1, retry.PostedCount);
        Assert.Equal(2, retry.AlreadyPostedCount);
        var latest = _Store.Runs.Single();
        Assert.True(latest.FindingObservations![1].NewlyPosted);
        Assert.Equal(3, FindingObservationCounts.From(latest.FindingObservations!).NewlyPosted);
        Assert.Equal(77, latest.Findings[1].ThreadId);
    }

    [Fact]
    public async Task Publication_and_decisions_share_claim_and_audit_survives_browser_cancellation()
    {
        var f = Finding("one") with { AnchorDowngraded = true };
        var run = Draft([f]) with { FindingObservations = [VerifiedObservation(f)] };
        _Store.Runs.Add(run);
        var id = run.FindingObservations![0].Id.ToString("N");
        await Approve(run, id);
        var claim = Guid.NewGuid();
        Assert.True(_Claims.TryClaim(Key, claim, out _));
        var request = new PublishSelectedDraftRequest("head-sha", [new(id, 1)]);
        Assert.Equal("busy", (await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None)).ErrorCode);
        _Claims.Release(Key, claim);
        using var browser = new CancellationTokenSource();
        _Source.AfterPost = () =>
        {
            var mutation = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims)
                .DecideAsync(run.Id, id, run.HeadSha, FindingDecisionState.Rejected, "no", "dashboard-session", 1, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(FindingDecisionStatus.Conflict, mutation.Status);
            browser.Cancel();
        };
        var result = await _Service.PublishSelectedAsync(run.Id, request, browser.Token);
        Assert.Equal(1, result.PostedCount);
        var latest = _Store.Runs.Single();
        Assert.True(latest.Findings[0].Published);
        Assert.NotNull(latest.Findings[0].ThreadId);
        Assert.True(latest.FindingObservations![0].NewlyPosted);
        Assert.Empty(_Source.Votes);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.StatusChanges);
    }

    [Fact]
    public async Task Technician_rejects_invalid_run_states_and_changed_approval_without_posts()
    {
        Assert.Equal("run-not-found", (await _Service.PublishSelectedAsync(Guid.NewGuid(), new("head-sha", [new("one", 1)]), CancellationToken.None)).ErrorCode);
        var queued = Guid.NewGuid();
        _Tracker.Set(queued, Key, RunState.Queued, kind: RunKind.ReviewDraft);
        Assert.Equal("run-not-publishable", (await _Service.PublishSelectedAsync(queued, new("head-sha", [new("one", 1)]), CancellationToken.None)).ErrorCode);
        foreach (var run in new[] { Draft([Finding("one")]) with { Pipeline = "Resolve" }, Draft([Finding("one")]) with { CompletedAt = null }, Draft([Finding("one")]) with { Success = false } })
        {
            _Store.Runs.Add(run);
            Assert.Equal("run-not-publishable", (await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new("one", 1)]), CancellationToken.None)).ErrorCode);
        }
        var failedStatus = Draft([Finding("one")]);
        _Store.Runs.Add(failedStatus);
        _Tracker.Set(failedStatus.Id, Key, RunState.Failed, kind: RunKind.ReviewDraft);
        Assert.Equal("run-not-publishable", (await _Service.PublishSelectedAsync(failedStatus.Id, new("head-sha", [new("one", 1)]), CancellationToken.None)).ErrorCode);
        var rejected = Draft([Finding("one")]);
        _Store.Runs.Add(rejected);
        await Approve(rejected, "one");
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(rejected.Id, ObservationId(rejected, "one"), rejected.HeadSha,
            FindingDecisionState.Rejected, "not useful", "dashboard-session", DateTimeOffset.UtcNow, 2), 1, CancellationToken.None);
        Assert.Equal("approval-conflict", (await _Service.PublishSelectedAsync(rejected.Id, new("head-sha", [new(ObservationId(rejected, "one"), 2)]), CancellationToken.None)).ErrorCode);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Technician_rechecks_head_before_each_write_and_reports_prewrite_failure_safely()
    {
        var run = Draft([Finding("one"), Finding("two")]);
        _Store.Runs.Add(run);
        await Approve(run, "one");
        await Approve(run, "two");
        var request = Selection(run, "one", "two");
        _Source.ThrowOnGetPullRequest = new InvalidOperationException("SECRET");
        var failed = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal("publication-failed", failed.ErrorCode);
        Assert.Equal(1, failed.FailedCount);
        Assert.Equal(1, failed.NotAttemptedCount);
        _Source.ThrowOnGetPullRequest = null;
        _Source.AfterPost = () => _Source.Pr = _Source.Pr with { SourceCommitSha = "changed" };
        var partial = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal("head-changed", partial.ErrorCode);
        Assert.Equal(1, partial.PostedCount);
        Assert.Equal(1, partial.NotAttemptedCount);
        Assert.Single(_Source.PostedFindings);
    }

    [Fact]
    public async Task Technician_lost_claim_leaves_remaining_findings_unattempted()
    {
        var run = Draft([Finding("one"), Finding("two")]);
        _Store.Runs.Add(run);
        await Approve(run, "one");
        await Approve(run, "two");
        var otherClaim = Guid.NewGuid();
        _Source.AfterPost = () =>
        {
            _Claims.Release(Key, _Claims.Snapshot()[Key]);
            Assert.True(_Claims.TryClaim(Key, otherClaim, out _));
        };
        var result = await _Service.PublishSelectedAsync(run.Id,
            Selection(run, "one", "two"), CancellationToken.None);
        Assert.Equal("busy", result.ErrorCode);
        Assert.Equal(1, result.PostedCount);
        Assert.Equal(1, result.NotAttemptedCount);
        Assert.Single(_Source.PostedFindings);
        Assert.True(_Claims.IsHeldBy(Key, otherClaim));
    }

    [Fact]
    public async Task Publication_and_new_post_attribution_are_atomic_even_when_separate_snapshot_save_would_fail()
    {
        var f = Finding("one");
        var run = Draft([f]) with { FindingObservations = [VerifiedObservation(f)] };
        _Store.Runs.Add(run);
        var id = run.FindingObservations![0].Id.ToString("N");
        await Approve(run, id);
        _Source.AfterPost = () => _Store.ThrowOnSave = new InvalidOperationException("SECRET");
        var request = new PublishSelectedDraftRequest("head-sha", [new(id, 1)]);
        var result = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.True(result.Accepted);
        Assert.Equal(1, result.PostedCount);
        Assert.NotNull(Assert.Single(result.Findings).ThreadId);
        Assert.True(_Store.Runs.Single().Findings[0].Published);
        Assert.True(Assert.Single(_Store.Runs.Single().FindingObservations!).NewlyPosted);
        _Store.ThrowOnSave = null;
        Assert.Equal(1, (await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None)).AlreadyPostedCount);
        Assert.True(Assert.Single(_Store.Runs.Single().FindingObservations!).NewlyPosted);
        Assert.Single(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false, RunKind.Review)]
    [InlineData(true, RunKind.Review)]
    [InlineData(false, RunKind.ReviewDraft)]
    [InlineData(true, RunKind.ReviewDraft)]
    public async Task Ambiguous_host_write_has_durable_intent_and_explicit_reconciliation_never_reposts(bool captured, RunKind kind)
    {
        var finding = Finding("ambiguous");
        var run = Draft([finding]) with { Pipeline = kind.ToString(), FindingObservations = captured
            ? [VerifiedObservation(finding)] : null };
        _Store.Runs.Add(run);
        var id = captured ? run.FindingObservations![0].Id.ToString("N") : "ambiguous";
        await Approve(run, id);
        if (!captured)
        {
            var denied = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
            Assert.Equal("ineligible-finding", denied.ErrorCode);
            Assert.Empty(_Source.PostedFindings);
            // Old attempted work remains reconcilable without candidate trust or a live matching head.
            _Store.Runs[0] = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
            _Source.Threads.Add(ObservedThread(77, run, "ambiguous"));
            _Source.Pr = _Source.Pr with { SourceCommitSha = "later-head" };
            var legacy = await _Service.ReconcileSelectedAsync(run.Id, new([id]), CancellationToken.None);
            Assert.Equal(1, legacy.AlreadyPostedCount);
            Assert.Empty(_Source.PostedFindings);
            return;
        }
        _Source.AfterPost = () => throw new InvalidOperationException("private transport failure");
        var outcome = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
        Assert.Equal(1, outcome.UnknownCount);
        Assert.True(_Store.Runs.Single().Findings[0].PublicationAttempted);
        if (captured) Assert.True(Assert.Single(_Store.Runs.Single().FindingObservations!).PublicationAttempted);
        else Assert.Null(_Store.Runs.Single().FindingObservations);
        Assert.False(_Store.Runs.Single().Findings[0].Published);
        _Source.AfterPost = null;
        var repeated = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
        Assert.False(repeated.Accepted);
        Assert.Equal(1, repeated.UnknownCount);
        Assert.Single(_Source.PostedFindings);
        var notObserved = await _Service.ReconcileSelectedAsync(run.Id, new([id]), CancellationToken.None);
        Assert.Equal(1, notObserved.UnknownCount);
        Assert.Single(_Source.PostedFindings);
        var posted = _Source.PostedFindings[0];
        _Source.Threads.Add(ObservedThread(posted.ThreadId, run, "ambiguous"));
        _Source.Pr = _Source.Pr with { SourceCommitSha = "later-head" };
        _Store.Runs[0] = _Store.Runs[0] with { FindingObservations = _Store.Runs[0].FindingObservations!
            .Select(o => o with { ValidatedLocation = null }).ToArray() };
        Assert.False(FindingEligibility.CanApprove(_Store.Runs[0], id, DecisionOrigin.Human));
        Assert.True(_Store.Runs[0].Findings[0].PublicationAttempted);
        var reconciled = await _Service.ReconcileSelectedAsync(run.Id, new([id]), CancellationToken.None);
        Assert.True(reconciled.Accepted);
        Assert.Equal(1, reconciled.AlreadyPostedCount);
        Assert.True(_Store.Runs.Single().Findings[0].Published);
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Source.GeneralComments);
    }

    [Theory]
    [InlineData(false, "fetch-failed")]
    [InlineData(true, "fetch-failed")]
    [InlineData(false, "head-changed")]
    [InlineData(true, "head-changed")]
    [InlineData(false, "claim-lost")]
    [InlineData(true, "claim-lost")]
    [InlineData(false, "cancelled")]
    [InlineData(true, "cancelled")]
    public async Task Definitive_prewrite_exit_clears_attempt_but_only_positive_drift_retires_intent(bool captured, string failure)
    {
        var finding = Finding("one");
        var run = Draft([finding]) with { FindingObservations = captured
            ? [VerifiedObservation(finding)] : null };
        _Store.Runs.Add(run);
        var id = captured ? run.FindingObservations![0].Id.ToString("N") : "one";
        await Approve(run, id);
        var request = new PublishSelectedDraftRequest("head-sha", [new(id, 1)]);
        if (!captured)
        {
            var denied = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
            Assert.Equal("ineligible-finding", denied.ErrorCode);
            Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
            Assert.Empty(_Source.PostedFindings);
            return;
        }
        using var browser = new CancellationTokenSource();
        var otherClaim = Guid.NewGuid();
        _Source.BeforeGetPullRequest = () =>
        {
            if (!_Store.Runs.Single().Findings[0].PublicationAttempted) return; // Final pin follows the durable attempt.
            Assert.True(_Store.Runs.Single().Findings[0].PublicationAttempted);
            switch (failure)
            {
                case "fetch-failed": _Source.ThrowOnGetPullRequest = new InvalidOperationException("private failure"); break;
                case "head-changed": _Source.Pr = _Source.Pr with { SourceCommitSha = "other-head" }; break;
                case "claim-lost":
                    _Claims.Release(Key, _Claims.Snapshot()[Key]);
                    Assert.True(_Claims.TryClaim(Key, otherClaim, out _));
                    break;
                case "cancelled":
                    browser.Cancel();
                    _Source.ThrowOnGetPullRequest = new OperationCanceledException(browser.Token);
                    break;
            }
        };
        var failed = await _Service.PublishSelectedAsync(run.Id, request, browser.Token);
        Assert.False(failed.Accepted);
        Assert.Equal(failure switch { "head-changed" => "head-changed", "claim-lost" => "busy", _ => "publication-failed" }, failed.ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        var saved = _Store.Runs.Single();
        Assert.False(saved.Findings[0].PublicationAttempted);
        if (captured) Assert.False(Assert.Single(saved.FindingObservations!).PublicationAttempted);
        else Assert.Null(saved.FindingObservations);
        if (failure == "claim-lost") Assert.True(_Claims.IsHeldBy(Key, otherClaim));
        _Claims.Release(Key, otherClaim);
        _Source.BeforeGetPullRequest = null;
        _Source.ThrowOnGetPullRequest = null;
        _Source.Pr = _Source.Pr with { SourceCommitSha = "head-sha" };
        var retry = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        if (failure == "head-changed")
        {
            Assert.Equal("publication-retired", retry.ErrorCode);
            Assert.Equal(1, retry.NotAttemptedCount);
            Assert.Equal("head-changed", _Store.Runs[0].Findings[0].PublicationRetiredReason);
            Assert.Empty(_Source.PostedFindings);
        }
        else
        {
            Assert.True(retry.Accepted);
            Assert.Equal(1, retry.PostedCount);
            Assert.Single(_Source.PostedFindings);
        }
    }

    [Fact]
    public async Task Intent_storage_failure_prevents_host_write_and_is_retryable_after_recovery()
    {
        var run = Draft([Finding("one")]);
        _Store.Runs.Add(run);
        await Approve(run, "one");
        var request = Selection(run, "one");
        _Store.ThrowOnPublicationIntent = new InvalidOperationException("private store failure");
        var failed = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal("publication-failed", failed.ErrorCode);
        Assert.Equal(PublishFindingStatus.Failed, Assert.Single(failed.Findings).Status);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs.Single().Findings[0].PublicationAttempted);
        _Store.ThrowOnPublicationIntent = null;
        Assert.Equal(1, (await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None)).PostedCount);
        Assert.Single(_Source.PostedFindings);
    }

    [Fact]
    public async Task Failed_prewrite_cleanup_retains_conservative_intent_and_never_replays()
    {
        var run = Draft([Finding("one")]);
        _Store.Runs.Add(run);
        await Approve(run, "one");
        var request = Selection(run, "one");
        _Source.BeforeGetPullRequest = () =>
        {
            if (!_Store.Runs.Single().Findings[0].PublicationAttempted) return;
            _Store.ThrowOnPublicationIntent = new InvalidOperationException("cleanup unavailable");
            _Source.ThrowOnGetPullRequest = new InvalidOperationException("prewrite failure");
        };
        var failed = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal("publication-unknown", failed.ErrorCode);
        Assert.Equal(PublishFindingStatus.Unknown, Assert.Single(failed.Findings).Status);
        Assert.True(_Store.Runs.Single().Findings[0].PublicationAttempted);
        Assert.Empty(_Source.PostedFindings);
        _Store.ThrowOnPublicationIntent = null;
        _Source.BeforeGetPullRequest = null;
        _Source.ThrowOnGetPullRequest = null;
        var retry = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal(1, retry.UnknownCount);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Later_cleanup_failure_preserves_confirmed_publication_and_unattempted_peers(bool captured)
    {
        var findings = new[] { Finding("one"), Finding("two"), Finding("three") };
        var run = Draft(findings) with { FindingObservations = captured
            ? findings.Select(VerifiedObservation).ToArray() : null };
        _Store.Runs.Add(run);
        var ids = captured ? run.FindingObservations!.Select(o => o.Id.ToString("N")).ToArray() : ["one", "two", "three"];
        foreach (var id in ids) await Approve(run, id);
        var request = new PublishSelectedDraftRequest("head-sha", ids.Select(id => new PublishFindingSelection(id, 1)).ToArray());
        if (!captured)
        {
            var denied = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
            Assert.Equal("ineligible-finding", denied.ErrorCode);
            Assert.All(_Store.Runs[0].Findings, f => Assert.False(f.PublicationAttempted));
            Assert.Empty(_Source.PostedFindings);
            return;
        }
        _Source.BeforeGetPullRequest = () =>
        {
            if (!_Store.Runs.Single().Findings[1].PublicationAttempted) return; // Second finding's final pin.
            Assert.True(_Store.Runs.Single().Findings[0].Published);
            Assert.True(_Store.Runs.Single().Findings[1].PublicationAttempted);
            _Store.ThrowOnPublicationIntent = new InvalidOperationException("cleanup unavailable");
            _Source.ThrowOnGetPullRequest = new InvalidOperationException("prewrite failure");
        };
        var result = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.False(result.Accepted);
        Assert.Equal("publication-unknown", result.ErrorCode);
        Assert.Equal(new[] { PublishFindingStatus.Posted, PublishFindingStatus.Unknown, PublishFindingStatus.NotAttempted }, result.Findings.Select(f => f.Status));
        Assert.Equal(1, result.PostedCount);
        Assert.Equal(1, result.UnknownCount);
        Assert.Equal(1, result.NotAttemptedCount);
        Assert.Equal(_Source.PostedFindings[0].ThreadId, result.Findings[0].ThreadId);
        Assert.Single(_Source.PostedFindings);
        var saved = _Store.Runs.Single();
        Assert.True(saved.Findings[0].Published);
        Assert.True(saved.Findings[1].PublicationAttempted);
        Assert.False(saved.Findings[2].PublicationAttempted);
        if (!captured) Assert.Null(saved.FindingObservations);
        _Store.ThrowOnPublicationIntent = null;
        _Source.BeforeGetPullRequest = null;
        _Source.ThrowOnGetPullRequest = null;
        var retry = await _Service.PublishSelectedAsync(run.Id, request, CancellationToken.None);
        Assert.Equal(new[] { PublishFindingStatus.AlreadyPosted, PublishFindingStatus.Unknown, PublishFindingStatus.Posted }, retry.Findings.Select(f => f.Status));
        Assert.Equal(new[] { "one", "three" }, _Source.PostedFindings.Select(p => p.Finding.DedupeKey));
    }

    [Fact]
    public async Task Malformed_payload_is_rejected_before_publication_or_intent()
    {
        var run = Draft([Finding("one")]);
        run = run with { Findings = [run.Findings[0] with { FindingJson = "invalid-json" }] };
        _Store.Runs.Add(run);
        await Approve(run, "one");
        var result = await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), CancellationToken.None);
        Assert.Equal("ineligible-finding", result.ErrorCode);
        Assert.Equal(PublishFindingStatus.NotAttempted, Assert.Single(result.Findings).Status);
        Assert.False(_Store.Runs.Single().Findings[0].PublicationAttempted);
        Assert.Empty(_Source.PostedFindings);
    }

    private static string ObservationId(ReviewRun run, string key) =>
        run.FindingObservations?.FirstOrDefault(o => o.DedupeKey == key)?.Id.ToString("N") ?? key;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Real_validated_reanchor_and_general_only_locations_remain_publishable(bool weak)
    {
        var dir = Path.Combine(Path.GetTempPath(), "draft-location-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "src", "file.cs"), "// header\nvar meaningfulValue = ReadImportantValue();\n}");
            var finding = Finding("one") with { Anchor = new("src/file.cs", weak ? 3 : 1, weak ? 3 : 1),
                Snippet = weak ? "}" : "var meaningfulValue = ReadImportantValue();" };
            var collector = new ReviewForge.Core.Reasoning.ReviewCollector();
            collector.AddFinding(finding);
            var original = Assert.Single(collector.FindingObservations);
            using var ctx = new ReviewForge.Core.Pipeline.ReviewContext(Key, DateTimeOffset.UtcNow)
            {
                Fetch = new() { ChangedFileManifest = [new("src/file.cs", ChangedFileType.Edit)] },
                Repository = new() { RepoDir = dir },
                Reasoning = new() { Collector = collector, Result = new ReviewResult { Findings = [finding], Narrative = new(), Uncertainties = [] } },
            };
            await new ReviewForge.Core.Pipeline.Stages.ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
            var accepted = Assert.Single(ctx.Validation.AcceptedFindings);
            var observation = Assert.Single(ctx.SnapshotFindingObservations());
            Assert.Equal(original.FindingJson, observation.FindingJson);
            var run = Draft([]) with
            {
                Findings = [new(accepted.DedupeKey!, accepted.RuleId, accepted.Severity, accepted.Title, accepted.Anchor!.FilePath,
                    accepted.Anchor.StartLine, null, FindingJson: JsonSerializer.Serialize(accepted, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
                FindingObservations = [observation],
            };
            _Store.Runs.Add(run);
            var id = observation.Id.ToString("N");
            await Approve(run, id);
            var result = await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
            Assert.True(result.Accepted, result.ErrorCode);
            Assert.Equal(1, result.PostedCount);
            Assert.Equal(weak ? 1 : 0, _Source.GeneralComments.Count);
            if (!weak) Assert.Equal(new FindingAnchor("src/file.cs", 2, 2), Assert.Single(_Source.PostedFindings).Finding.Anchor);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("file")]
    [InlineData("line")]
    [InlineData("null")]
    [InlineData("zero")]
    [InlineData("negative")]
    [InlineData("reversed")]
    [InlineData("empty")]
    [InlineData("downgrade")]
    [InlineData("clear-downgrade")]
    public async Task Valid_approval_cannot_publish_substituted_location(string change)
    {
        var finding = Finding("one") with { AnchorDowngraded = change == "clear-downgrade" };
        var run = Draft([finding]);
        var id = ObservationId(run, "one");
        _Store.Runs.Add(run);
        await Approve(run, id);
        var decision = Assert.Single(await _Store.GetFindingDecisionsAsync(run.Id, CancellationToken.None));
        Assert.True(FindingEligibility.CanPublish(run, id, decision));
        var substituted = finding with
        {
            Anchor = change switch
            {
                "file" => new("other.cs", 900, 900), "line" => new("src/file.cs", 900, 900),
                "null" => null, "zero" => new("src/file.cs", 0, 0), "negative" => new("src/file.cs", -1, -1),
                "reversed" => new("src/file.cs", 4, 3), "empty" => new("", 4, 4), _ => finding.Anchor,
            },
            AnchorDowngraded = change == "downgrade",
        };
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with
            { FindingJson = JsonSerializer.Serialize(substituted, new JsonSerializerOptions(JsonSerializerDefaults.Web)) }] };
        Assert.False(FindingEligibility.CanPublish(_Store.Runs[0], id, decision));
        Assert.False((await _Service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None)).Accepted);
        Assert.False((await _Service.PublishAsync(run.Id, ["one"], CancellationToken.None)).Accepted);
        Assert.Equal(0, (await _Service.PublishAsync(run.Id, null, CancellationToken.None)).PublishedCount);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.GeneralComments);
        Assert.Empty(_Source.Replies);
    }

    [Theory]
    [InlineData("selected", false)]
    [InlineData("selected", true)]
    [InlineData("legacy-selected", false)]
    [InlineData("legacy-selected", true)]
    [InlineData("legacy-all", false)]
    [InlineData("legacy-all", true)]
    public async Task Plain_publication_rejects_accepted_only_applied_fix(string path, bool includeSuggestions)
    {
        var finding = Finding("one");
        var run = Draft([finding]);
        var id = ObservationId(run, "one");
        _Store.Runs.Add(run);
        await Approve(run, id);
        var approval = Assert.Single(await _Store.GetFindingDecisionsAsync(run.Id, CancellationToken.None));
        Assert.True(FindingEligibility.CanPublish(run, id, approval));
        var modified = finding with
        {
            AppliedFix = new("different-key", new("other.cs", 900, 900, "different replacement", "different rationale")),
        };
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with
            { FindingJson = JsonSerializer.Serialize(modified, new JsonSerializerOptions(JsonSerializerDefaults.Web)) }] };
        var runs = new RunSubmissionService(_Queue, _Tracker, _Claims, _Store,
            TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
        var service = new DraftReviewService(_Store, _Source, _Claims, runs, _Store,
            Options.Create(new ReviewOptions { IncludeSuggestedFix = includeSuggestions }), new FakeChatClientFactory(_Chat));

        if (path == "selected")
        {
            var result = await service.PublishSelectedAsync(run.Id, new("head-sha", [new(id, 1)]), CancellationToken.None);
            Assert.False(result.Accepted);
            Assert.Equal("ineligible-finding", result.ErrorCode);
        }
        else
        {
            var result = await service.PublishAsync(run.Id, path == "legacy-selected" ? ["one"] : null, CancellationToken.None);
            Assert.Equal(0, result.PublishedCount);
            if (path == "legacy-selected") Assert.False(result.Accepted);
        }
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Empty(_Source.GeneralComments);
        Assert.Empty(_Source.Replies);
        Assert.False(_Store.Runs.Single().Findings[0].PublicationAttempted);
        Assert.False(_Store.Runs.Single().Findings[0].Published);
    }

    [Fact]
    public async Task Historical_applied_fix_reconciles_without_new_publication_permission()
    {
        var finding = Finding("historical") with
        {
            AppliedFix = new("historical-key", new("src/file.cs", 4, 4, "historical replacement", "historical rationale")),
        };
        var run = Draft([finding]) with { FindingObservations = null };
        run = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
        _Store.Runs.Add(run);
        _Source.Threads.Add(ObservedThread(77, run, "historical"));
        _Source.Pr = _Source.Pr with { SourceCommitSha = "later-head" };
        Assert.False(FindingEligibility.CanApprove(run, "historical", DecisionOrigin.Human));

        var result = await _Service.ReconcileSelectedAsync(run.Id, new(["historical"]), CancellationToken.None);

        Assert.True(result.Accepted);
        Assert.Equal(1, result.AlreadyPostedCount);
        Assert.True(_Store.Runs.Single().Findings[0].Published);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.PostedSuggestions);
        Assert.Empty(_Source.GeneralComments);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.StatusChanges);
        Assert.Empty(_Source.Votes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_publish_all_handles_more_than_one_hundred_eligible_findings(bool alreadyPublished)
    {
        var findings = Enumerable.Range(1, 101).Select(index => Finding($"finding-{index}")).ToArray();
        var run = Draft(findings);
        if (alreadyPublished)
            run = run with { Findings = run.Findings.Select((row, index) => row with
                { Published = true, ThreadId = index + 1000 }).ToArray() };
        _Store.Runs.Add(run);
        foreach (var observation in run.FindingObservations!)
            await Approve(run, observation.Id.ToString("N"));

        var result = await _Service.PublishAsync(run.Id, null, CancellationToken.None);

        Assert.True(result.Accepted, result.Error);
        Assert.Equal(alreadyPublished ? 0 : 101, result.PublishedCount);
        Assert.Equal(alreadyPublished ? 101 : 0, result.AlreadyPublishedCount);
        Assert.Equal(findings.Select(finding => finding.DedupeKey), result.Findings.Select(finding => finding.FindingId));
        Assert.All(result.Findings, finding => Assert.Equal(alreadyPublished
            ? PublishFindingStatus.AlreadyPosted : PublishFindingStatus.Posted, finding.Status));
        Assert.Equal(alreadyPublished ? 0 : 101, _Source.PostedFindings.Count);
        Assert.All(_Store.Runs.Single().Findings, finding => Assert.True(finding.Published));
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.GeneralComments);
        var nextClaim = Guid.NewGuid();
        Assert.True(_Claims.TryClaim(Key, nextClaim, out _));
        _Claims.Release(Key, nextClaim);
    }

    private static PublishSelectedDraftRequest Selection(ReviewRun run, params string[] keys) =>
        new(run.HeadSha, keys.Select(key => new PublishFindingSelection(ObservationId(run, key), 1)).ToArray());

    private async Task Approve(ReviewRun run, string id) => Assert.True(await _Store.TryAppendFindingDecisionAsync(
        FindingDecision.Record(run.Id, ObservationId(run, id), run.HeadSha, FindingDecisionState.Approved, null, "dashboard-session", DateTimeOffset.UtcNow, 1), 0, CancellationToken.None));

    private static FindingObservation VerifiedObservation(RichFinding finding) => FindingEvidence.Model(finding);

    private static ReviewRun Draft(IReadOnlyList<RichFinding> findings)
    {
        var now = DateTimeOffset.UtcNow;
        return new ReviewRun(Guid.NewGuid(), Key, "head-sha", ReviewKind.Full,
            now.AddMinutes(-1), now, true,
            findings.Select(f => new StoredFinding(
                    f.DedupeKey!, f.RuleId, f.Severity, f.Title, f.Anchor?.FilePath, f.Anchor?.StartLine,
                    null, FindingJson: JsonSerializer.Serialize(f, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
                .ToArray(),
            Pipeline: nameof(RunKind.ReviewDraft), FindingObservations: findings.Select(VerifiedObservation).ToArray());
    }

    private static RichFinding Finding(string key) => new()
    {
        RuleId = "test/rule",
        Title = key,
        Severity = "high",
        Category = "bug",
        Description = "description",
        Snippet = "snippet",
        Suggestion = "suggestion",
        Anchor = new FindingAnchor("src/file.cs", 4, 4),
        DedupeKey = key,
    };
}
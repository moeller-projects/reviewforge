using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed partial class DraftReviewServiceTests
{
    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Completed_reviews_share_query_decisions_comparison_and_plain_publication(RunKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one"), Finding("two")]) with { Pipeline = kind.ToString() };
        _Store.Runs.Add(run);
        var runs = new RunSubmissionService(_Queue, _Tracker, _Claims, _Store, TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RunSubmissionService>.Instance);
        var decisions = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims);
        var details = new RunDetailsService(runs, _Store, _Store);

        Assert.True((await _Service.GetFindingsAsync(run.Id, ct)).Success);
        Assert.True((await _Service.CompareAsync(run.Id, new CompareDraftRequest(run.HeadSha), ct)).Accepted);
        Assert.Equal(FindingDecisionStatus.Saved, (await decisions.DecideAsync(run.Id, ObservationId(run, "one"), run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        var batch = await decisions.DecideBatchAsync(run.Id, new(run.HeadSha,
            [new(ObservationId(run, "two"), 0, FindingDecisionState.Approved, null)]), "dashboard-session", ct);
        Assert.Null(batch.ErrorCode);
        Assert.Equal(BatchFindingDecisionStatus.Saved, Assert.Single(batch.Items).Status);
        Assert.All((await details.GetAsync(run.Id, ct))!.Findings, f => Assert.True(f.CanDecide));

        var first = await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct);
        Assert.True(first.Accepted, first.ErrorCode);
        Assert.Equal(1, first.PostedCount);
        var second = await _Service.PublishAsync(run.Id, ["two"], ct);
        Assert.True(second.Accepted, second.Error);
        Assert.Equal(1, second.PublishedCount);
        Assert.True((await _Service.ReconcileSelectedAsync(run.Id, new([ObservationId(run, "one")]), ct)).Accepted);
        var retry = await _Service.PublishAsync(run.Id, null, ct);
        Assert.True(retry.Accepted, retry.Error);
        Assert.Equal(2, retry.AlreadyPublishedCount);
        Assert.Equal(2, _Source.PostedFindings.Count);
        Assert.All(await _Store.GetFindingDecisionsAsync(run.Id, ct), d => Assert.Equal(DecisionOrigin.Human, d.Origin));
        var stored = (await _Store.GetRunAsync(run.Id, ct))!;
        Assert.Equal(run.Pipeline, stored.Pipeline);
        Assert.Equal(run.StartedAt, stored.StartedAt);
        Assert.Equal(run.CompletedAt, stored.CompletedAt);
        Assert.Equal(run.Findings.Select(f => ReviewForge.Core.Domain.FindingEligibility.ReadPayload(f.FindingJson)! with { Comparison = null }),
            stored.Findings.Select(f => ReviewForge.Core.Domain.FindingEligibility.ReadPayload(f.FindingJson)! with { Comparison = null }));
        Assert.Null(await _Store.GetFixContinuationAsync(run.Id, ct));
        Assert.Empty(await _Store.GetPushedFixesAsync(run.Pr, run.Id, ct));
        Assert.Empty(await _Queue.GetPendingAsync([run.Pr], ct));
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.GeneralComments);
        Assert.Empty(_Source.StatusChanges);
        Assert.Empty(_Source.Votes);
        Assert.Equal(0, _Claims.ActiveCount);
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Completed_review_publication_never_implicitly_approves_unverified_findings(RunKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = kind.ToString() };
        run = run with { FindingObservations = [run.FindingObservations![0] with
        {
            Verification = FindingVerificationStatus.Unverified,
            VerificationReason = "disabled", VerificationProvenance = "verification-policy",
        }] };
        _Store.Runs.Add(run);
        Assert.True((await _Service.GetFindingsAsync(run.Id, ct)).Success);
        var pending = await _Service.PublishAsync(run.Id, null, ct);
        Assert.True(pending.Accepted, pending.Error);
        Assert.Equal(0, pending.PublishedCount);
        Assert.Equal("approval-conflict", (await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).ErrorCode);
        Assert.Empty(await _Store.GetFindingDecisionsAsync(run.Id, ct));
        Assert.Empty(_Source.PostedFindings);
        var decisions = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims);
        Assert.Equal(FindingDecisionStatus.Saved, (await decisions.DecideAsync(run.Id, ObservationId(run, "one"), run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        Assert.True((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted);
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Source.StatusChanges);
        Assert.Empty(_Source.Votes);
        Assert.Null(await _Store.GetFixContinuationAsync(run.Id, ct));
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("batch")]
    [InlineData("compare")]
    [InlineData("selected")]
    [InlineData("legacy")]
    [InlineData("reconcile")]
    public async Task Completed_normal_review_uses_each_existing_external_boundary(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = nameof(RunKind.Review) };
        _Store.Runs.Add(run);
        var id = ObservationId(run, "one");
        var decisions = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims);
        if (operation is "selected" or "legacy" or "reconcile") await Approve(run, id);
        if (operation == "reconcile")
        {
            _Store.Runs[0] = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
            _Source.Threads.Add(ObservedThread(77, run, "one"));
        }
        switch (operation)
        {
            case "decision":
                Assert.Equal(FindingDecisionStatus.Saved, (await decisions.DecideAsync(run.Id, id, run.HeadSha,
                    FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
                break;
            case "batch":
                Assert.Null((await decisions.DecideBatchAsync(run.Id, new(run.HeadSha,
                    [new(id, 0, FindingDecisionState.Approved, null)]), "header-key", ct)).ErrorCode);
                break;
            case "compare": Assert.True((await _Service.CompareAsync(run.Id, new CompareDraftRequest(run.HeadSha), ct)).Accepted); break;
            case "selected": Assert.True((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted); break;
            case "legacy": Assert.True((await _Service.PublishAsync(run.Id, ["one"], ct)).Accepted); break;
            case "reconcile": Assert.True((await _Service.ReconcileSelectedAsync(run.Id, new([id]), ct)).Accepted); break;
        }
        Assert.Empty(_Source.StatusChanges);
        Assert.Empty(_Source.Votes);
        Assert.Null(await _Store.GetFixContinuationAsync(run.Id, ct));
        Assert.Equal(0, _Claims.ActiveCount);
    }

    [Fact]
    public async Task Selected_publication_reports_unavailable_when_execution_authority_cannot_be_read()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = nameof(RunKind.Review) };
        _Store.Runs.Add(run);
        _Store.ThrowOnFixContinuationRead = true;
        var result = await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct);
        Assert.False(result.Accepted);
        Assert.Equal("publication-unavailable", result.ErrorCode);
        Assert.Equal(PublishFindingStatus.NotAttempted, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.PostedFindings);
        Assert.Equal(0, _Claims.ActiveCount);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("selected")]
    [InlineData("compare")]
    [InlineData("reconcile")]
    public async Task Normal_review_external_operations_recheck_completed_authority_under_original_claim(string operation)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = nameof(RunKind.Review) };
        _Store.Runs.Add(run);
        await Approve(run, "one");
        var reads = 0;
        _Store.BeforeGetRun = _ =>
        {
            if (++reads != 2) return;
            Assert.Equal(1, _Claims.ActiveCount);
            _Store.Runs[0] = run with { Success = false };
        };
        switch (operation)
        {
            case "legacy": Assert.False((await _Service.PublishAsync(run.Id, ["one"], ct)).Accepted); break;
            case "selected": Assert.False((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted); break;
            case "compare": Assert.False((await _Service.CompareAsync(run.Id, new CompareDraftRequest(run.HeadSha), ct)).Accepted); break;
            case "reconcile": Assert.False((await _Service.ReconcileSelectedAsync(run.Id, new([ObservationId(run, "one")]), ct)).Accepted); break;
        }
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.StatusChanges);
        Assert.Empty(_Source.Votes);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.Null(_Store.Runs[0].Findings[0].PublicationIntent);
        Assert.Equal(0, _Claims.ActiveCount);
    }

    [Fact]
    public async Task Completed_source_row_is_not_external_authority_while_continuation_or_execution_completion_is_pending()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = nameof(RunKind.Review) };
        _Store.Runs.Add(run);
        var checkpoint = await _Store.CreateFixContinuationAsync(new(run.Id, run.HeadSha,
            new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.Single, null, null, 2),
            [new("command", FixOrigin.LlmCommanded, null, new(7, new("code.cs", 1, 1), null, "original"), DateTimeOffset.UtcNow)])
            { Pr = run.Pr }, ct);
        var decisions = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims);
        async Task AssertBlocked()
        {
            Assert.False((await _Service.GetFindingsAsync(run.Id, ct)).Success);
            Assert.False((await _Service.CompareAsync(run.Id, new CompareDraftRequest(run.HeadSha), ct)).Accepted);
            Assert.False((await _Service.PublishAsync(run.Id, null, ct)).Accepted);
            Assert.False((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted);
            Assert.False((await _Service.ReconcileSelectedAsync(run.Id, new([ObservationId(run, "one")]), ct)).Accepted);
            Assert.Equal(FindingDecisionStatus.RunNotEditable, (await decisions.DecideAsync(run.Id, ObservationId(run, "one"), run.HeadSha,
                FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
            Assert.Equal("run-not-editable", (await decisions.DecideBatchAsync(run.Id, new(run.HeadSha,
                [new(ObservationId(run, "one"), 0, FindingDecisionState.Approved, null)]), "header-key", ct)).ErrorCode);
            Assert.Empty(await _Store.GetFindingDecisionsAsync(run.Id, ct));
            Assert.Empty(_Source.PostedFindings);
            Assert.Equal(0, _Claims.ActiveCount);
        }
        await AssertBlocked();
        await _Store.AdvanceFixContinuationAsync(run.Id, checkpoint.Revision, "command",
            checkpoint.Progress[0] with { Status = FixContinuationStatus.Skipped, Outcome = "declined" }, ct);
        await AssertBlocked();
        await _Store.FinalizeExecutionAsync(run.Id, DateTimeOffset.UtcNow, ct);
        Assert.True((await _Service.GetFindingsAsync(run.Id, ct)).Success);
        Assert.Equal(FindingDecisionStatus.Saved, (await decisions.DecideAsync(run.Id, ObservationId(run, "one"), run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        Assert.True((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted);
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.Votes);
        Assert.Empty(_Source.StatusChanges);
    }

    [Theory]
    [InlineData("Resolve", true, true)]
    [InlineData("unknown", true, true)]
    [InlineData("Review", false, true)]
    [InlineData("Review", true, false)]
    [InlineData("ReviewDraft", false, true)]
    [InlineData("ReviewDraft", true, false)]
    public async Task External_review_boundaries_reject_nonreview_unfinished_or_failed_rows(string pipeline, bool complete, bool success)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Draft([Finding("one")]) with { Pipeline = pipeline, Success = success };
        if (!complete) run = run with { CompletedAt = null };
        _Store.Runs.Add(run);
        Assert.False((await _Service.GetFindingsAsync(run.Id, ct)).Success);
        Assert.False((await _Service.CompareAsync(run.Id, new CompareDraftRequest(run.HeadSha), ct)).Accepted);
        Assert.False((await _Service.PublishAsync(run.Id, null, ct)).Accepted);
        Assert.False((await _Service.PublishSelectedAsync(run.Id, Selection(run, "one"), ct)).Accepted);
        Assert.False((await _Service.ReconcileSelectedAsync(run.Id, new([ObservationId(run, "one")]), ct)).Accepted);
        var decisions = new FindingDecisionService(_Store, _Store, TimeProvider.System, _Claims);
        Assert.Equal(FindingDecisionStatus.RunNotEditable, (await decisions.DecideAsync(run.Id, ObservationId(run, "one"), run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        Assert.Equal("run-not-editable", (await decisions.DecideBatchAsync(run.Id, new(run.HeadSha,
            [new(ObservationId(run, "one"), 0, FindingDecisionState.Approved, null)]), "header-key", ct)).ErrorCode);
        Assert.Empty(await _Store.GetFindingDecisionsAsync(run.Id, ct));
        Assert.Empty(_Source.PostedFindings);
        Assert.Equal(0, _Claims.ActiveCount);
    }
}

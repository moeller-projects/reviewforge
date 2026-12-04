using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Templates;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DuplicatePublicationTests
{
    private readonly FakeFindingStore _Store = new();
    private readonly FakeFindingDuplicateStore _Duplicates;
    private readonly FakePullRequestSource _Source = new();
    private readonly ScriptedChatClient _Chat = new();
    private readonly InFlightClaims _Claims = new();
    private readonly RunSubmissionService _Runs;
    private readonly PublishPipeline _Pipeline;
    private readonly DraftReviewService _Drafts;
    private readonly FindingDuplicateService _Service;

    public DuplicatePublicationTests()
    {
        _Duplicates = new(_Store);
        _Runs = new(new ReviewQueue(), new RunTracker(), _Claims, _Store, TimeProvider.System,
            NullLogger<RunSubmissionService>.Instance);
        _Pipeline = new(new CompareFindingsStage(_Source, new FakeChatClientFactory(_Chat),
            ScribanTextTemplateRenderer.Default, _Duplicates), NullLogger<ReviewPipeline>.Instance);
        _Drafts = new(_Store, _Source, _Claims, _Runs, _Store, Options.Create(new ReviewOptions()), _Pipeline, _Duplicates);
        _Service = new(_Store, _Duplicates, _Source, _Claims, _Pipeline, TimeProvider.System);
    }

    [Fact]
    public async Task Fresh_comparison_suppresses_duplicate_without_marking_it_published()
    {
        var run = await Draft();
        Discussion();
        Verdict("Duplicate");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new("one", 1)]), TestContext.Current.CancellationToken);
        Assert.True(result.Accepted);
        Assert.Equal(PublishFindingStatus.SuppressedDuplicate, Assert.Single(result.Findings).Status);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs.Single().Findings.Single().Published);
        Assert.False(_Store.Runs.Single().Findings.Single().PublicationAttempted);
        Assert.Equal(FindingDuplicateStatus.Duplicate, Assert.Single(await _Duplicates.GetAssessmentsAsync(run.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Uncertain_match_does_not_suppress()
    {
        var run = await Draft();
        Discussion();
        Verdict("Uncertain");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new("one", 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
        Assert.Single(_Source.PostedFindings);
    }

    [Fact]
    public async Task Comparison_failure_stops_entire_selection_before_any_host_write()
    {
        var run = await Draft();
        Discussion();
        _Chat.ThrowOnResponse = new TimeoutException("provider unavailable");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new("one", 1)]), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Equal("comparison-unavailable", result.ErrorCode);
        Assert.All(result.Findings, f => Assert.Equal(PublishFindingStatus.NotAttempted, f.Status));
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.GeneralComments);
        Assert.False(_Store.Runs.Single().Findings.Single().PublicationAttempted);
        Assert.True(_Claims.TryClaim(run.Pr, Guid.NewGuid(), out _));
    }

    [Fact]
    public async Task Standalone_checks_unapproved_findings_and_never_posts()
    {
        var run = await Draft(approve: false);
        Discussion();
        Verdict("Duplicate");
        Assert.True((await _Service.CheckAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        Assert.Single(await _Duplicates.GetAssessmentsAsync(run.Id, TestContext.Current.CancellationToken));
        Assert.Empty(await _Store.GetFindingDecisionsAsync(run.Id, TestContext.Current.CancellationToken));
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.GeneralComments);
    }

    [Fact]
    public async Task Explicit_override_survives_fresh_comparison_and_new_discussions()
    {
        var run = await Draft();
        Discussion();
        Verdict("Duplicate");
        Assert.True((await _Service.CheckAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        Assert.True((await _Service.OverrideAsync(run.Id, new("one", run.HeadSha), "dashboard-session", TestContext.Current.CancellationToken)).Accepted);
        Discussion(8);
        Verdict("Duplicate", 8);
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new("one", 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
        Assert.Single(_Source.PostedFindings);
        Assert.Equal("dashboard-session", Assert.Single(await _Duplicates.GetOverridesAsync(run.Id, TestContext.Current.CancellationToken)).Actor);
    }

    [Fact]
    public async Task Rejects_stale_heads_unknown_findings_and_unchecked_overrides()
    {
        var run = await Draft();
        Assert.Equal("head-changed", (await _Service.CheckAsync(run.Id, new("old-head"), TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("finding-not-found", (await _Service.OverrideAsync(run.Id, new("other", run.HeadSha), "header-key", TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("duplicate-assessment-required", (await _Service.OverrideAsync(run.Id, new("one", run.HeadSha), "header-key", TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("invalid-actor", (await _Service.OverrideAsync(run.Id, new("one", run.HeadSha), "invented", TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Empty(await _Duplicates.GetOverridesAsync(run.Id, TestContext.Current.CancellationToken));
    }

    private async Task<ReviewRun> Draft(bool approve = true)
    {
        var finding = new RichFinding { DedupeKey = "one", RuleId = "bug", Title = "Null crash", Severity = "high",
            Category = "bug", Description = "Missing null guard", Snippet = "x.Use()", Anchor = new("a.cs", 3, 3) };
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("org", "project", "repo", 1), "head-sha", ReviewKind.Full,
            now.AddMinutes(-1), now, true,
            [new("one", "bug", "high", "Null crash", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            Pipeline: nameof(RunKind.ReviewDraft));
        _Store.Runs.Add(run);
        if (approve) Assert.True(await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, "one", run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", now, 1), 0, TestContext.Current.CancellationToken));
        return run;
    }

    [Fact]
    public async Task Rechecking_updates_assessment_without_changing_approval_or_publication()
    {
        var run = await Draft();
        Discussion();
        Verdict("Duplicate");
        Assert.True((await _Service.CheckAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        var first = Assert.Single(await _Duplicates.GetAssessmentsAsync(run.Id, TestContext.Current.CancellationToken));
        Assert.Equal(FindingDuplicateStatus.Duplicate, first.Status);
        Verdict("Uncertain");
        Assert.True((await _Service.CheckAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        var updated = Assert.Single(await _Duplicates.GetAssessmentsAsync(run.Id, TestContext.Current.CancellationToken));
        Assert.Equal(first.FindingId, updated.FindingId);
        Assert.Equal(FindingDuplicateStatus.Uncertain, updated.Status);
        Assert.Equal(FindingDecisionState.Approved, Assert.Single(await _Store.GetFindingDecisionsAsync(run.Id, TestContext.Current.CancellationToken)).State);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mcp_publication_uses_the_same_observation_identity_and_override_as_the_ui(bool selected)
    {
        var ct = TestContext.Current.CancellationToken;
        var run = await Draft(approve: false);
        var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var observation = FindingObservation.Create(finding) with
        { Validation = FindingValidationStatus.Accepted, Verification = FindingVerificationStatus.Confirmed };
        var id = observation.Id.ToString("N");
        _Store.Runs[0] = run with { FindingObservations = [observation] };
        var tools = new ReviewForgeMcpTools(_Runs, _Source, Options.Create(new ResolveOptions()),
            Options.Create(new VerifyFindingsOptions { Enabled = true }), _Drafts);
        Assert.Equal(id, Assert.Single((await tools.GetReviewFindings(run.Id, ct)).Findings).FindingId);
        Assert.False((await tools.PublishReviewFindings(run.Id, [finding.DedupeKey!], ct)).Accepted);
        Discussion();
        void MatchingVerdict() => _Chat.Reset(ScriptedChatClient.Text(JsonSerializer.Serialize(new
            { assessments = new[] { new { findingId = id, status = "Duplicate", threadIds = new[] { 7 }, reason = "Same defect" } } })));
        MatchingVerdict();
        Assert.True((await _Service.CheckAsync(run.Id, new(run.HeadSha), ct)).Accepted);
        Assert.True((await _Service.OverrideAsync(run.Id, new(id, run.HeadSha), "dashboard-session", ct)).Accepted);
        MatchingVerdict();
        var published = await tools.PublishReviewFindings(run.Id, selected ? [id] : null, ct);
        Assert.True(published.Accepted);
        Assert.Equal(1, published.PublishedCount);
        Assert.Single(_Source.PostedFindings);
        Assert.Equal(id, Assert.Single(await _Duplicates.GetAssessmentsAsync(run.Id, ct)).FindingId);
    }

    [Fact]
    public async Task Ordinary_review_assessments_use_the_same_observation_identity_as_details()
    {
        var draft = await Draft(approve: false);
        var finding = JsonSerializer.Deserialize<RichFinding>(draft.Findings[0].FindingJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var observation = FindingObservation.Create(finding) with { Validation = FindingValidationStatus.Accepted };
        _Store.Runs[0] = draft with { Pipeline = nameof(RunKind.Review), FindingObservations = [observation] };
        await _Duplicates.SaveAssessmentsAsync([new(draft.Id, observation.Id.ToString("N"), draft.HeadSha, FindingDuplicateStatus.Duplicate, [7], "Same defect", DateTimeOffset.UtcNow)], TestContext.Current.CancellationToken);
        var details = await new RunDetailsService(_Runs, _Store, _Store, duplicates: _Duplicates).GetAsync(draft.Id, TestContext.Current.CancellationToken);
        Assert.Equal(observation.Id.ToString("N"), Assert.Single(details!.Findings).FindingId);
        Assert.Equal(FindingDuplicateStatus.Duplicate, details.Findings[0].DuplicateAssessment?.Status);
    }

    [Fact]
    public async Task Assessment_persistence_failure_prevents_publication()
    {
        var run = await Draft();
        _Duplicates.ThrowOnSave = true;
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new("one", 1)]), TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Equal("comparison-unavailable", result.ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs.Single().Findings.Single().PublicationAttempted);
    }

    private void Discussion(int id = 7) => _Source.Threads.Add(new(id, null, ReviewThreadStatus.Active,
        [new("colleague", "Colleague", false, "Missing null guard causes a crash", DateTimeOffset.UtcNow)], new("a.cs", 3, 3)));
    private void Verdict(string status, int thread = 7) => _Chat.Reset(ScriptedChatClient.Text(JsonSerializer.Serialize(new
        { assessments = new[] { new { findingId = "one", status, threadIds = new[] { thread }, reason = "Same underlying null crash" } } })));
}

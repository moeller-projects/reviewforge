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
        var observation = FindingObservation.Create(finding) with { Validation = FindingValidationStatus.Accepted, Verification = FindingVerificationStatus.Confirmed };
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("org", "project", "repo", 1), "head-sha", ReviewKind.Full, now.AddMinutes(-1), now, true,
            [new("key", "bug", "high", "Crash", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, JsonOptions))],
            Pipeline: nameof(RunKind.ReviewDraft), FindingObservations: captured ? [observation] : null);
        await _Store.SaveRunAsync(run, TestContext.Current.CancellationToken);
        var id = captured ? observation.Id.ToString("N") : "key";
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Approved, null, "header-key", now, 1), 0, TestContext.Current.CancellationToken);
        return (run, id);
    }

    private void Discussion(ReviewThreadStatus status = ReviewThreadStatus.Active) => _Source.Threads = [new(7, null, status,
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
    [InlineData("timeout", "comparison-timeout")]
    [InlineData("deadline", "comparison-timeout")]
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
        if (scenario == "timeout") _Chat.ThrowOnResponse = new TimeoutException("private timeout details");
        if (scenario == "deadline") _Chat.ThrowOnResponse = new OperationCanceledException("private deadline details");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_discussions_are_compared_intact_during_refresh_and_selected_publication(bool publish)
    {
        var (run, id) = await Draft();
        Discussion();
        _Source.Threads[0] = _Source.Threads[0] with
        {
            Comments = [new("human", "Reviewer", false, new string('x', 100_000), DateTimeOffset.UtcNow)],
        };

        Verdict("Duplicate");
        var accepted = publish
            ? (await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken)).Accepted
            : (await _Drafts.CompareAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted;

        Assert.True(accepted);
        Assert.Equal(1, _Chat.Calls);
        var prompt = JsonSerializer.Deserialize<JsonElement>(_Chat.Received[0].Last().Text!);
        Assert.Equal(new string('x', 100_000), prompt.GetProperty("discussions")[0].GetProperty("comments")[0].GetProperty("text").GetString());
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.Equal(FindingComparisonStatus.Duplicate, _Store.Runs[0].FindingObservations![0].Comparison!.Status);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Caller_cancellation_keeps_each_boundary_contract_and_internal_cancellation_reports_timeout(bool publish, bool callerCancelled)
    {
        var (run, id) = await Draft();
        Discussion();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        _Chat.ThrowOnResponse = new OperationCanceledException("private deadline details");
        if (callerCancelled) _Chat.CancelOnResponseFailure = cancellation;

        async Task<string?> Execute() => publish
            ? (await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), cancellation.Token)).ErrorCode
            : (await _Drafts.CompareAsync(run.Id, new(run.HeadSha), cancellation.Token)).ErrorCode;
        if (callerCancelled && !publish) await Assert.ThrowsAnyAsync<OperationCanceledException>(Execute);
        else Assert.Equal(callerCancelled ? "publication-failed" : "comparison-timeout", await Execute());

        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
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
    [InlineData(true, ReviewThreadStatus.Active)]
    [InlineData(false, ReviewThreadStatus.Active)]
    [InlineData(true, ReviewThreadStatus.WontFix)]
    [InlineData(false, ReviewThreadStatus.WontFix)]
    [InlineData(true, ReviewThreadStatus.ByDesign)]
    [InlineData(false, ReviewThreadStatus.ByDesign)]
    public async Task Publication_rechecks_persists_and_explains_suppression_then_clears_it_when_discussion_closes(bool captured, ReviewThreadStatus status)
    {
        var (run, id) = await Draft(captured);
        Discussion(status);
        Verdict("Duplicate");
        var request = new PublishSelectedDraftRequest(run.HeadSha, [new(id, 1)]);
        var result = await _Drafts.PublishSelectedAsync(run.Id, request, TestContext.Current.CancellationToken);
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
    [InlineData(ReviewThreadStatus.WontFix, ReviewThreadStatus.ByDesign)]
    [InlineData(ReviewThreadStatus.ByDesign, ReviewThreadStatus.Active)]
    [InlineData(ReviewThreadStatus.Active, ReviewThreadStatus.WontFix)]
    public async Task Publication_recompares_fresh_decision_toggles_instead_of_trusting_prior_suppression(
        ReviewThreadStatus before, ReviewThreadStatus after)
    {
        var (run, id) = await Draft();
        Discussion(before);
        Verdict("Duplicate");
        Assert.True((await _Drafts.CompareAsync(run.Id, new(run.HeadSha), TestContext.Current.CancellationToken)).Accepted);
        Assert.Equal(1, _Chat.Calls);
        _Source.Threads[0] = _Source.Threads[0] with { Status = after };
        Verdict("Uncertain");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        var outcome = Assert.Single(result.Findings);
        Assert.Equal(PublishFindingStatus.Posted, outcome.Status);
        Assert.Equal(FindingComparisonStatus.Uncertain,
            Assert.Single((await _Drafts.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken)).Findings).Comparison!.Status);
        Assert.Equal(2, _Chat.Calls);
        var discussion = JsonSerializer.Deserialize<JsonElement>(_Chat.Received.Last().Last().Text!)
            .GetProperty("discussions")[0];
        Assert.Equal(after.ToString(), discussion.GetProperty("status").GetString());
        Assert.Single(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.StatusChanges);
        Assert.Equal(after, _Source.Threads[0].Status);
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix)]
    [InlineData(ReviewThreadStatus.ByDesign)]
    public async Task New_impact_does_not_update_or_reopen_a_same_key_decision_thread(ReviewThreadStatus status)
    {
        var (run, id) = await Draft();
        OwnDiscussion();
        _Source.Threads[0] = _Source.Threads[0] with { Status = status };
        var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)! with
            { Description = "The same operation newly exposes another tenant's data." };
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(finding, JsonOptions) }] };
        Verdict("NoMatch");
        var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
        Assert.Equal(PublishFindingStatus.Posted, Assert.Single(result.Findings).Status);
        Assert.Equal(finding.Description, Assert.Single(_Source.PostedFindings).Finding.Description);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.StatusChanges);
        Assert.Equal(status, _Source.Threads[0].Status);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Update_target_losing_ownership_after_intent_stops_before_write_and_clears_intent(bool legacy)
    {
        var (run, id) = await Draft();
        OwnDiscussion();
        Verdict("NoMatch");
        var reads = 0;
        _Source.BeforeGetThreads = _ =>
        {
            if (++reads == 2)
            {
                Assert.True(_Store.Runs[0].Findings[0].PublicationAttempted);
                _Source.Threads[0] = _Source.Threads[0] with
                {
                    Comments = [new("human", "Reviewer", false, "Human-owned thread", DateTimeOffset.UtcNow)],
                };
            }
            return Task.CompletedTask;
        };

        if (legacy)
            await Assert.ThrowsAsync<InvalidOperationException>(() => _Drafts.PublishAsync(run.Id, null, TestContext.Current.CancellationToken));
        else
        {
            var result = await _Drafts.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), TestContext.Current.CancellationToken);
            Assert.Equal("publication-failed", result.ErrorCode);
            Assert.Equal(PublishFindingStatus.Failed, Assert.Single(result.Findings).Status);
        }

        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.False(_Store.Runs[0].FindingObservations![0].PublicationAttempted);
        Assert.Empty(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
        Assert.True(_Claims.TryClaim(run.Pr, Guid.NewGuid(), out _));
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
        var tools = new ReviewForgeMcpTools(_Runs, _Source, Options.Create(new ResolveOptions()), _Drafts);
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
        Assert.Equal(storage ? "comparison-unavailable" : "comparison-timeout", result.ErrorCode);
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

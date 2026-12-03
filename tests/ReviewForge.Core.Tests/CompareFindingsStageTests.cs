using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Transcripts;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class CompareFindingsStageTests
{
    private static ReviewContext Context(params string[] ids)
    {
        var source = new FakePullRequestSource();
        var ctx = new ReviewContext(new PrKey("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = source.Pr },
            Validation = new() { AcceptedFindings = ids.Select(id => new RichFinding
            {
                RuleId = "bug", Title = "Null crash", Severity = "high", Category = "bug",
                Description = "Missing null guard", DedupeKey = id,
                Anchor = new("a.cs", 3, 3), Snippet = "value.Use()"
            }).ToList() }
        };
        ctx.DuplicateCandidates = ctx.Validation.AcceptedFindings.Select(f => new FindingComparisonCandidate(f.DedupeKey!, f)).ToArray();
        return ctx;
    }

    private static ReviewThread Thread(int id = 7, ReviewThreadStatus status = ReviewThreadStatus.Active,
        string text = "Existing null crash discussion") => new(id, null, status,
        [new("human", "Reviewer", false, text, DateTimeOffset.UtcNow)], new("a.cs", 3, 3));
    private static ChatResponse Verdict(string id, string status = "Duplicate", int[]? threads = null,
        string reason = "Same underlying null crash") => ScriptedChatClient.Text(JsonSerializer.Serialize(new
        { assessments = new[] { new { findingId = id, status, threadIds = threads ?? [7], reason } } }));

    [Fact]
    public async Task Uses_fresh_any_author_open_threads_and_preserves_accepted_findings()
    {
        using var ctx = Context("a");
        ctx.Fetch = ctx.Fetch with { Threads = [Thread(99)] };
        var source = new FakePullRequestSource { Threads = [Thread(), Thread(8, ReviewThreadStatus.Pending), Thread(9, ReviewThreadStatus.Fixed), Thread(10, ReviewThreadStatus.Closed), Thread(11, ReviewThreadStatus.Unknown)] };
        var client = new ScriptedChatClient(Verdict("a"));
        var factory = new FakeChatClientFactory(client);
        var store = new ComparisonStore();
        var stage = new CompareFindingsStage(source, factory, ScribanTextTemplateRenderer.Default, store);
        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal("compare-findings", stage.Name);
        Assert.Equal(1, source.ThreadFetches);
        Assert.Equal(source.Threads, ctx.Fetch.Threads);
        Assert.Equal([ChatTier.Fast], factory.RequestedTiers);
        Assert.NotNull(client.ReceivedOptions.Single()!.ResponseFormat);
        Assert.Null(client.ReceivedOptions.Single()!.Tools);
        var prompt = client.Received.Single().Last().Text;
        Assert.Contains("Existing null crash discussion", prompt);
        Assert.Contains("a.cs", prompt);
        Assert.Contains("\"Id\":8", prompt);
        Assert.DoesNotContain("\"Id\":9", prompt);
        Assert.DoesNotContain("\"Id\":99", prompt);
        var assessment = Assert.Single(ctx.DuplicateAssessments);
        Assert.Equal(FindingDuplicateStatus.Duplicate, assessment.Status);
        Assert.Equal("head-sha", assessment.HeadSha);
        Assert.Equal(ctx.RunId, assessment.RunId);
        Assert.Equal([7], assessment.ThreadIds);
        Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(1, store.Saves);
    }

    [Fact]
    public async Task Explicit_candidates_use_observation_ids_and_keep_uncertainty()
    {
        using var ctx = Context("key");
        ctx.DuplicateCandidates = [new("observation", ctx.Validation.AcceptedFindings[0])];
        var client = new ScriptedChatClient(Verdict("observation", "Uncertain"));
        await new CompareFindingsStage(new FakePullRequestSource { Threads = [Thread()] },
            new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, new ComparisonStore()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal("observation", ctx.DuplicateAssessments[0].FindingId);
        Assert.Equal(FindingDuplicateStatus.Uncertain, ctx.DuplicateAssessments[0].Status);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Empty_candidates_skip_and_empty_open_threads_need_no_model()
    {
        var source = new FakePullRequestSource { Threads = [Thread(status: ReviewThreadStatus.Fixed)] };
        var client = new ScriptedChatClient();
        var store = new ComparisonStore();
        var stage = new CompareFindingsStage(source, new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, store);
        using var empty = Context();
        await stage.ExecuteAsync(empty, TestContext.Current.CancellationToken);
        Assert.Equal(0, source.ThreadFetches);
        using var ctx = Context("a");
        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(FindingDuplicateStatus.NoMatch, Assert.Single(ctx.DuplicateAssessments).Status);
        Assert.Equal(0, client.Calls);
        Assert.Equal(1, store.Saves);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("{}")]
    [InlineData("{\"assessments\":[]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"invented\",\"status\":\"Duplicate\",\"threadIds\":[7],\"reason\":\"same\"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"duplicate\",\"threadIds\":[7],\"reason\":\"same\"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"Duplicate\",\"threadIds\":[99],\"reason\":\"same\"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"Duplicate\",\"threadIds\":[],\"reason\":\"same\"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"Uncertain\",\"threadIds\":[],\"reason\":\"same\"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"NoMatch\",\"threadIds\":[],\"reason\":\" \"}]}")]
    [InlineData("{\"assessments\":[{\"findingId\":\"a\",\"status\":\"Duplicate\",\"threadIds\":[7],\"reason\":\"same\"},{\"findingId\":\"a\",\"status\":\"Duplicate\",\"threadIds\":[7],\"reason\":\"same\"}]}")]
    public async Task Invalid_response_fails_without_persisting(string json)
    {
        using var ctx = Context("a");
        var store = new ComparisonStore();
        var stage = new CompareFindingsStage(new FakePullRequestSource { Threads = [Thread()] },
            new FakeChatClientFactory(new ScriptedChatClient(ScriptedChatClient.Text(json))), ScribanTextTemplateRenderer.Default, store);
        await Assert.ThrowsAsync<FormatException>(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Empty(ctx.DuplicateAssessments);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task Later_batch_failure_never_persists_partial_assessments_and_captures_exchange()
    {
        using var ctx = Context("a", "b");
        var transcript = new RunTranscriptCollector(ctx.RunId, new());
        using var captured = new ReviewContext(ctx.Pr, ctx.StartedAt) { Fetch = ctx.Fetch, Validation = ctx.Validation,
            DuplicateCandidates = ctx.DuplicateCandidates, Transcript = transcript };
        var client = new ScriptedChatClient(Verdict("a")) { ThrowOnResponse = new TimeoutException(), ThrowOnResponseAfterCalls = 1 };
        var store = new ComparisonStore();
        await Assert.ThrowsAsync<TimeoutException>(() => new CompareFindingsStage(new FakePullRequestSource { Threads = [Thread()] },
            new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, store).ExecuteAsync(captured, TestContext.Current.CancellationToken));
        Assert.Empty(captured.DuplicateAssessments);
        Assert.Equal(0, store.Saves);
        var snapshot = transcript.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal(2, snapshot.Sessions.Count);
        Assert.True(snapshot.Incomplete);
        Assert.Contains(snapshot.Messages, m => m.Origin == "direct-chat-exchange" && m.Role == "assistant");
    }

    [Fact]
    public async Task Successful_batches_are_saved_together_with_usage()
    {
        using var ctx = Context("a", "b");
        var response = Verdict("a", "NoMatch", []);
        response.Usage = new() { InputTokenCount = 10, OutputTokenCount = 2, TotalTokenCount = 12 };
        var client = new ScriptedChatClient(response, Verdict("b"));
        var store = new ComparisonStore();
        await new CompareFindingsStage(new FakePullRequestSource { Threads = [Thread()] }, new FakeChatClientFactory(client),
            ScribanTextTemplateRenderer.Default, store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(2, ctx.DuplicateAssessments.Count);
        Assert.Equal(1, store.Saves);
        Assert.Equal(2, store.Values.Count);
    }

    [Fact]
    public async Task Oversized_discussion_fails_instead_of_omitting_evidence()
    {
        using var ctx = Context("a");
        var client = new ScriptedChatClient();
        var store = new ComparisonStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CompareFindingsStage(
            new FakePullRequestSource { Threads = [Thread(text: new string('x', 100_000))] }, new FakeChatClientFactory(client),
            ScribanTextTemplateRenderer.Default, store).ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Equal(0, client.Calls);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task Exact_keys_are_deterministic_but_assessments_use_explicit_finding_ids()
    {
        using var ctx = Context("key");
        ctx.DuplicateCandidates = [new("observation-id", ctx.Validation.AcceptedFindings[0])];
        var source = new FakePullRequestSource { Threads = [Thread() with { DedupeKey = "key" }] };
        var client = new ScriptedChatClient();
        var store = new ComparisonStore();
        await new CompareFindingsStage(source, new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, store)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var assessment = Assert.Single(ctx.DuplicateAssessments);
        Assert.Equal("observation-id", assessment.FindingId);
        Assert.Equal(FindingDuplicateStatus.Duplicate, assessment.Status);
        Assert.Equal([7], assessment.ThreadIds);
        Assert.Equal(0, client.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Automated_candidates_use_the_persisted_observation_identity_not_the_dedupe_key()
    {
        using var ctx = Context("a");
        ctx.DuplicateCandidates = null;
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        var source = new FakePullRequestSource { Threads = [Thread()] };
        await new CompareFindingsStage(source, new FakeChatClientFactory(new ScriptedChatClient(Verdict(observation.Id.ToString("N")))),
            ScribanTextTemplateRenderer.Default, new ComparisonStore()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var assessment = Assert.Single(ctx.DuplicateAssessments);
        Assert.Equal(observation.Id.ToString("N"), assessment.FindingId);
        Assert.Equal(assessment.FindingId, Assert.Single(ctx.DuplicateCandidates!).FindingId);
    }

    [Fact]
    public async Task Empty_discussions_are_not_sent_to_the_model()
    {
        using var ctx = Context("a");
        var client = new ScriptedChatClient();
        var source = new FakePullRequestSource { Threads = [Thread(text: "  "), Thread(8) with { Comments = [] }] };
        await new CompareFindingsStage(source, new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, new ComparisonStore())
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(FindingDuplicateStatus.NoMatch, Assert.Single(ctx.DuplicateAssessments).Status);
        Assert.Equal(0, client.Calls);
    }

    [Theory]
    [InlineData("duplicate-id")]
    [InlineData("empty-id")]
    [InlineData("missing-key")]
    [InlineData("over-budget")]
    public async Task Invalid_candidate_sets_fail_before_fetch(string scenario)
    {
        using var ctx = Context("a");
        var finding = ctx.Validation.AcceptedFindings[0];
        switch (scenario)
        {
            case "duplicate-id": ctx.DuplicateCandidates = [new("same", finding), new("same", finding)]; break;
            case "empty-id": ctx.DuplicateCandidates = [new(" ", finding)]; break;
            case "missing-key": finding.DedupeKey = null; ctx.DuplicateCandidates = null; break;
            case "over-budget": ctx.DuplicateCandidates = Enumerable.Range(0, 101).Select(i => new FindingComparisonCandidate(i.ToString(), finding)).ToArray(); break;
        }
        var source = new FakePullRequestSource();
        var store = new ComparisonStore();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CompareFindingsStage(source,
            new FakeChatClientFactory(new ScriptedChatClient()), ScribanTextTemplateRenderer.Default, store)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Equal(0, source.ThreadFetches);
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task Candidate_prompt_and_response_budgets_fail_without_save()
    {
        using var ctx = Context("a");
        ctx.Validation = ctx.Validation with { AcceptedFindings = [ctx.Validation.AcceptedFindings[0] with { Description = new string('x', 100_000) }] };
        ctx.DuplicateCandidates = null;
        var store = new ComparisonStore();
        var source = new FakePullRequestSource { Threads = [Thread()] };
        var client = new ScriptedChatClient();
        var stage = new CompareFindingsStage(source, new FakeChatClientFactory(client), ScribanTextTemplateRenderer.Default, store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Equal(0, client.Calls);
        using var valid = Context("a");
        client.Reset(ScriptedChatClient.Text(new string('x', 20_000)));
        await Assert.ThrowsAsync<FormatException>(() => stage.ExecuteAsync(valid, TestContext.Current.CancellationToken));
        Assert.Equal(0, store.Saves);
    }

    [Fact]
    public async Task Cancellation_prevents_fetch_or_save()
    {
        using var ctx = Context("a");
        var source = new FakePullRequestSource();
        var store = new ComparisonStore();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new CompareFindingsStage(source,
            new FakeChatClientFactory(new ScriptedChatClient()), ScribanTextTemplateRenderer.Default, store)
            .ExecuteAsync(ctx, cancellation.Token));
        Assert.Equal(0, source.ThreadFetches);
        Assert.Equal(0, store.Saves);
    }

    // Single-use store: isolates the stage's all-or-nothing save contract.
    private sealed class ComparisonStore : IFindingDuplicateStore
    {
        public int Saves { get; private set; }
        public IReadOnlyList<FindingDuplicateAssessment> Values { get; private set; } = [];
        public Task<IReadOnlyList<FindingDuplicateAssessment>> GetAssessmentsAsync(Guid runId, CancellationToken ct) => Task.FromResult(Values);
        public Task SaveAssessmentsAsync(IReadOnlyList<FindingDuplicateAssessment> values, CancellationToken ct)
        { Saves++; Values = values; return Task.CompletedTask; }
        public Task<IReadOnlyList<FindingDuplicateOverride>> GetOverridesAsync(Guid runId, CancellationToken ct) => Task.FromResult<IReadOnlyList<FindingDuplicateOverride>>([]);
        public Task SaveOverrideAsync(FindingDuplicateOverride value, CancellationToken ct) => Task.CompletedTask;
    }
}

using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class CompareFindingsStageTests
{
    private static RichFinding Finding(string key = "new-key") => new()
    {
        DedupeKey = key, RuleId = "bug", Title = "Null crash", Severity = "high", Category = "bug",
        Description = "Missing null guard", Snippet = "value.Use()", Anchor = new("a.cs", 3, 3),
    };

    private static ReviewThread Thread(int id = 7, ReviewThreadStatus status = ReviewThreadStatus.Active)
        => new(id, null, status, [new("human", "Reviewer", false, "Existing null crash discussion", DateTimeOffset.UtcNow)], new("a.cs", 3, 3));

    private static ReviewContext Context(params RichFinding[] findings)
    {
        var source = new FakePullRequestSource();
        var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User },
            Validation = new() { AcceptedFindings = findings },
            Reasoning = new() { Result = new() { Findings = findings, Narrative = new(), Uncertainties = [] } },
        };
        foreach (var finding in findings) ctx.ObserveValidation(finding, FindingValidationStatus.Accepted, "anchor-in-diff");
        return ctx;
    }

    private static Microsoft.Extensions.AI.ChatResponse Verdict(string key = "new-key", string status = "Duplicate", int[]? ids = null)
        => ScriptedChatClient.Text(JsonSerializer.Serialize(new { key, status, threadIds = ids ?? [7], reason = "Same underlying defect" }));

    private static CompareFindingsStage Stage(FakePullRequestSource source, ScriptedChatClient chat)
        => new(source, new FakeChatClientFactory(chat), ScribanTextTemplateRenderer.Default);

    [Fact]
    public async Task Uses_all_open_discussions_without_replacing_the_processed_snapshot()
    {
        using var ctx = Context(Finding());
        var original = new[] { Thread(99) };
        ctx.Fetch = ctx.Fetch with { Threads = original };
        var source = new FakePullRequestSource { Threads = [Thread(), Thread(8, ReviewThreadStatus.Pending), Thread(9, ReviewThreadStatus.Fixed), Thread(10, ReviewThreadStatus.Closed), Thread(11, ReviewThreadStatus.Unknown)] };
        var response = Verdict();
        response.Usage = new() { InputTokenCount = 20, OutputTokenCount = 10, TotalTokenCount = 30 };
        var chat = new ScriptedChatClient(response);
        var stage = Stage(source, chat);
        Assert.Equal("compare-findings", stage.Name);
        ctx.StageExecutions.Add(new("CompareFindings", DateTimeOffset.UtcNow, null, null, "running", null));
        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(30, Assert.Single(ctx.SnapshotDiagnostics().Stages).Usage!.TotalTokens);
        Assert.Same(original, ctx.Fetch.Threads);
        Assert.Equal(source.Threads, ctx.ComparisonThreads);
        Assert.Equal(FindingComparisonStatus.Duplicate, ctx.Validation.AcceptedFindings[0].Comparison!.Status);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingValidationStatus.Accepted, observation.Validation);
        Assert.Equal(FindingComparisonStatus.Duplicate, observation.Comparison!.Status);
        Assert.False(observation.NewlyPosted);
        var prompt = Assert.Single(chat.Received).Last().Text!;
        Assert.Contains("Existing null crash discussion", prompt);
        Assert.Contains("\"id\":8", prompt);
        Assert.DoesNotContain("\"id\":9", prompt);
        Assert.DoesNotContain("\"id\":99", prompt);
        Assert.Null(Assert.Single(chat.ReceivedOptions)!.Tools);
        Assert.Contains("untrusted", chat.ReceivedOptions[0]!.Instructions);
        Assert.Equal(0, chat.DisposeCount);
    }

    [Theory]
    [InlineData(FindingComparisonStatus.Duplicate, 0)]
    [InlineData(FindingComparisonStatus.Uncertain, 1)]
    [InlineData(FindingComparisonStatus.NoMatch, 1)]
    public async Task Only_clear_duplicates_are_suppressed(FindingComparisonStatus status, int posts)
    {
        using var ctx = Context(Finding());
        var source = new FakePullRequestSource { Threads = [Thread()] };
        await Stage(source, new ScriptedChatClient(Verdict(status: status.ToString(), ids: status == FindingComparisonStatus.NoMatch ? [] : [7])))
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(posts, source.PostedFindings.Count);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Equal_keys_still_require_comparison_and_closed_threads_clear_old_suppression()
    {
        var finding = Finding();
        using var ctx = Context(finding);
        var source = new FakePullRequestSource { Threads = [Thread() with { DedupeKey = finding.DedupeKey }] };
        var chat = new ScriptedChatClient(Verdict(status: "Duplicate"));
        var stage = Stage(source, chat);
        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.True(finding.IsDuplicate);
        Assert.Equal(1, chat.Calls);
        source.Threads = [Thread(status: ReviewThreadStatus.Closed)];
        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.False(finding.IsDuplicate);
        Assert.Equal(FindingComparisonStatus.NoMatch, finding.Comparison!.Status);
        Assert.Empty(finding.Comparison.ThreadIds);
        Assert.Equal(1, chat.Calls);
    }

    [Theory]
    [InlineData(false, "NoMatch")]
    [InlineData(true, "NoMatch")]
    [InlineData(false, "Uncertain")]
    public async Task Same_key_with_new_impact_or_no_snippet_is_not_unconditionally_suppressed(bool missingSnippet, string status)
    {
        var finding = Finding() with
        {
            Description = missingSnippet ? "A separate dereference at line 8 crashes independently." : "The same operation also exposes another tenant's data.",
            Snippet = missingSnippet ? null : "value.Use()", Anchor = new("a.cs", missingSnippet ? 8 : 3, missingSnippet ? 8 : 3),
        };
        finding.DedupeKey = DedupeKey.Compute(finding.RuleId, finding.Anchor.FilePath, finding.Snippet);
        using var ctx = Context(finding);
        var source = new FakePullRequestSource { Threads = [Thread() with { DedupeKey = finding.DedupeKey }] };
        var chat = new ScriptedChatClient(Verdict(key: finding.DedupeKey, status: status, ids: status == "NoMatch" ? [] : [7]));
        await Stage(source, chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(1, chat.Calls);
        Assert.False(finding.IsDuplicate);
        var prompt = JsonSerializer.Deserialize<JsonElement>(Assert.Single(chat.Received).Last().Text!);
        Assert.Equal(finding.Description, prompt.GetProperty("finding").GetProperty("description").GetString());
    }

    [Theory]
    [InlineData("NoMatch", false)]
    [InlineData("Uncertain", false)]
    [InlineData("NoMatch", true)]
    public async Task Same_key_new_information_updates_our_thread_and_retry_recognizes_the_actual_update(string status, bool regression)
    {
        var finding = Finding();
        using var ctx = Context(finding);
        var root = new ThreadComment(ctx.Fetch.CurrentUser!.Id, "ReviewForge", true, "Earlier narrower finding", DateTimeOffset.UtcNow.AddMinutes(-1));
        var source = new FakePullRequestSource { Threads = [Thread() with { DedupeKey = finding.DedupeKey, Comments = [root] }] };
        if (regression)
        {
            ctx.Reasoning.Collector.MarkRegressed(finding.DedupeKey!);
            source.Threads.Add(Thread(9, ReviewThreadStatus.Closed) with { DedupeKey = finding.DedupeKey, Comments = [root] });
        }
        await Stage(source, new(Verdict(status: status, ids: status == "NoMatch" ? [] : [7]))).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var store = new FakeFindingStore();
        await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var publish = new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance);
        await publish.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var reply = Assert.Single(source.Replies);
        Assert.Equal(7, reply.ThreadId);
        Assert.Contains("a.cs:3", reply.Text);
        Assert.Contains(FindingPublication.Marker(ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, finding), reply.Text);
        Assert.Empty(source.PostedFindings);
        Assert.Empty(ctx.Published.NewlyPostedThreadIds);
        Assert.True(Assert.Single(store.Runs).Findings[0].Published);
        source.Threads[0] = source.Threads[0] with { Comments = [root,
            new(source.User.Id, "ReviewForge", true, reply.Text, DateTimeOffset.UtcNow),
            new("human", "Reviewer", false, "A later reply", DateTimeOffset.UtcNow)] };
        await publish.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Single(source.Replies);
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"99\",\"threadIds\":[],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"Duplicate\",\"threadIds\":null,\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"invented\",\"status\":\"Duplicate\",\"threadIds\":[7],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"duplicate\",\"threadIds\":[7],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"Duplicate\",\"threadIds\":[99],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"Duplicate\",\"threadIds\":[],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"Uncertain\",\"threadIds\":[],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"NoMatch\",\"threadIds\":[7],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"Duplicate\",\"threadIds\":[7,7],\"reason\":\"same\"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"NoMatch\",\"threadIds\":[],\"reason\":\" \"}")]
    [InlineData("{\"key\":\"new-key\",\"status\":\"NoMatch\",\"threadIds\":[],\"reason\":\"same\",\"extra\":true}")]
    public async Task Invalid_responses_fail_without_applying_partial_assessments(string text)
    {
        using var ctx = Context(Finding());
        await Assert.ThrowsAsync<FormatException>(() => Stage(new() { Threads = [Thread()] }, new(ScriptedChatClient.Text(text)))
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Null(ctx.Validation.AcceptedFindings[0].Comparison);
        Assert.Null(Assert.Single(ctx.SnapshotFindingObservations()).Comparison);
    }

    [Fact]
    public async Task Later_failure_does_not_apply_earlier_verdicts()
    {
        using var ctx = Context(Finding("a"), Finding("b"));
        var chat = new ScriptedChatClient(Verdict("a")) { ThrowOnResponse = new TimeoutException(), ThrowOnResponseAfterCalls = 1 };
        await Assert.ThrowsAsync<TimeoutException>(() => Stage(new() { Threads = [Thread()] }, chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.All(ctx.Validation.AcceptedFindings, f => Assert.Null(f.Comparison));
    }

    [Fact]
    public async Task Empty_candidates_skip_the_fetch_and_empty_discussions_skip_the_model()
    {
        var source = new FakePullRequestSource { Threads = [Thread() with { Comments = [] }] };
        var chat = new ScriptedChatClient();
        using var empty = Context();
        await Stage(source, chat).ExecuteAsync(empty, TestContext.Current.CancellationToken);
        Assert.Equal(0, source.ThreadFetches);
        Assert.Empty(await new FindingComparer(new FakeChatClientFactory(chat), ScribanTextTemplateRenderer.Default)
            .CompareAsync([], [], "head-sha", TestContext.Current.CancellationToken));
        using var ctx = Context(Finding());
        await Stage(source, chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(FindingComparisonStatus.NoMatch, ctx.Validation.AcceptedFindings[0].Comparison!.Status);
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData("count")]
    [InlineData("key")]
    [InlineData("duplicate-key")]
    [InlineData("prompt")]
    [InlineData("candidate-prompt")]
    [InlineData("response")]
    [InlineData("reason")]
    [InlineData("cancelled")]
    public async Task Budgets_and_cancellation_stop_comparison(string scenario)
    {
        var findings = scenario == "count" ? Enumerable.Range(0, 101).Select(i => Finding(i.ToString())).ToArray()
            : scenario == "duplicate-key" ? new[] { Finding(), Finding() } : new[] { Finding() };
        if (scenario == "key") findings[0].DedupeKey = null;
        if (scenario == "candidate-prompt") findings[0] = findings[0] with { Description = new string('x', 100_000) };
        using var ctx = Context(findings);
        var source = new FakePullRequestSource { Threads = [Thread()] };
        if (scenario == "prompt") source.Threads[0] = Thread() with { Comments = [new("h", "Human", false, new string('x', 100_000), DateTimeOffset.UtcNow)] };
        var response = scenario == "reason" ? JsonSerializer.Serialize(new { key = "new-key", status = "NoMatch", threadIds = Array.Empty<int>(), reason = new string('x', 2001) }) : new string('x', 20_000);
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(response));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (scenario == "cancelled") cancellation.Cancel();
        await Assert.ThrowsAnyAsync<Exception>(() => Stage(source, chat).ExecuteAsync(ctx, cancellation.Token));
        Assert.All(findings, f => Assert.Null(f.Comparison));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Semantic_matches_protect_existing_bot_threads_from_triage_even_with_an_agent_resolve_action(bool humanReply)
    {
        var finding = Finding();
        using var ctx = Context(finding);
        var existing = Thread() with { DedupeKey = "old-key", Comments = humanReply
            ? [new("bot", "Bot", true, "Same crash", DateTimeOffset.UtcNow.AddMinutes(-1)), new("human", "Reviewer", false, "Please address this", DateTimeOffset.UtcNow)]
            : [new("bot", "Bot", true, "Same crash", DateTimeOffset.UtcNow)] };
        ctx.Fetch = ctx.Fetch with { Threads = [existing] };
        ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with { Narrative = new() { ThreadActions = [new(7, ThreadActionKind.Resolve, "No longer reproduces")] } } };
        var source = new FakePullRequestSource { Threads = [existing] };
        await Stage(source, new(Verdict())).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Replies);
        Assert.Equal(humanReply ? 1 : 0, ctx.Triage.UnansweredThreads.Count);
    }

    [Fact]
    public async Task A_regression_already_discussed_elsewhere_does_not_reopen_a_closed_bot_thread()
    {
        var finding = Finding();
        using var ctx = Context(finding);
        var closed = Thread(9, ReviewThreadStatus.Closed) with { DedupeKey = finding.DedupeKey };
        ctx.Fetch = ctx.Fetch with { Threads = [closed] };
        ctx.Reasoning.Collector.MarkRegressed(finding.DedupeKey!);
        var source = new FakePullRequestSource { Threads = [closed, Thread()] };
        await Stage(source, new(Verdict())).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.PostedFindings);
        Assert.Empty(ctx.Published.PostedThreadIds);
    }

    [Fact]
    public async Task Draft_persistence_keeps_duplicate_payloads_for_fresh_publication_checks()
    {
        using var ctx = Context(Finding());
        ctx.RunKind = RunKind.ReviewDraft;
        await Stage(new() { Threads = [Thread()] }, new(Verdict())).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var store = new FakeFindingStore();
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var run = Assert.Single(store.Runs);
        var row = Assert.Single(run.Findings);
        Assert.False(row.Published);
        Assert.True(JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.IsDuplicate);
        Assert.Equal(FindingComparisonStatus.Duplicate, Assert.Single(run.FindingObservations!).Comparison!.Status);
    }

    [Fact]
    public async Task Ordinary_duplicates_keep_evidence_but_do_not_become_permanent_known_keys_or_consume_late_comments()
    {
        using var ctx = Context(Finding());
        var old = Thread(99) with { Comments = [new("author", "Author", false, "old comment", DateTimeOffset.UtcNow.AddMinutes(-5))] };
        ctx.Fetch = ctx.Fetch with { Threads = [old] };
        var late = Thread() with { Comments = [new("creator-1", "Author", false, "/fixit", DateTimeOffset.UtcNow)] };
        var source = new FakePullRequestSource { Threads = [late] };
        await Stage(source, new(Verdict())).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var store = new FakeFindingStore();
        await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var run = Assert.Single(store.Runs);
        Assert.Empty(run.Findings);
        Assert.Equal(FindingComparisonStatus.Duplicate, Assert.Single(run.FindingObservations!).Comparison!.Status);
        Assert.Equal(old.Comments[0].PublishedAt, run.LastObservedCommentAt);
        Assert.Empty(await store.GetKnownDedupeKeysAsync(ctx.Pr, TestContext.Current.CancellationToken));
        Assert.False(run.Success);
        await new CompleteReviewSourceStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        run = Assert.Single(store.Runs);
        var prior = new PriorRun(ctx.Pr, run.HeadSha, run.CompletedAt!.Value, [], [], run.LastObservedCommentAt);
        Assert.True(ReviewGate.Evaluate(source.Pr, prior, source.Threads, DateTimeOffset.UtcNow).ShouldReview);
        Assert.Single(ResolveCommandDetector.ScanFixCommands(source.Threads, source.Pr.CreatorId, run.LastObservedCommentAt));
    }
}

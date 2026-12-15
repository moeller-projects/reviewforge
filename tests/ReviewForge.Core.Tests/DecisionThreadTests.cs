using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class DecisionThreadTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 4, 12, 0, 0, TimeSpan.Zero);
    private static readonly PrKey Key = new("o", "p", "r", 1);
    private static readonly PullRequest Pr = new(1, "title", null, "head", "base", "url", false, "creator", "Creator");

    [Theory]
    [InlineData(ReviewThreadStatus.Unknown, 0, false)]
    [InlineData(ReviewThreadStatus.Active, 1, false)]
    [InlineData(ReviewThreadStatus.Fixed, 2, false)]
    [InlineData(ReviewThreadStatus.Closed, 3, false)]
    [InlineData(ReviewThreadStatus.Pending, 4, false)]
    [InlineData(ReviewThreadStatus.WontFix, 5, true)]
    [InlineData(ReviewThreadStatus.ByDesign, 6, true)]
    public void Status_values_preserve_numeric_serialization(ReviewThreadStatus status, int value, bool decision)
    {
        Assert.Equal(value, (int)status);
        var json = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(json, JsonSerializer.Serialize(status));
        Assert.Equal(status, JsonSerializer.Deserialize<ReviewThreadStatus>(json));
        Assert.Equal(decision, Thread(status).IsDecision);
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix)]
    [InlineData(ReviewThreadStatus.ByDesign)]
    public void Decisions_are_not_pending_or_unanswered(ReviewThreadStatus status)
    {
        var thread = Thread(status);

        Assert.False(thread.HasPendingHumanReply);
        Assert.Empty(RunClassifier.PendingReplies([thread]));
        Assert.Empty(ThreadTriage.Unanswered([thread], []));
        Assert.Empty(ThreadTriage.Plan([thread], [], []));
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, ThreadActionKind.Answer)]
    [InlineData(ReviewThreadStatus.WontFix, ThreadActionKind.Resolve)]
    [InlineData(ReviewThreadStatus.WontFix, ThreadActionKind.Reopen)]
    [InlineData(ReviewThreadStatus.ByDesign, ThreadActionKind.Answer)]
    [InlineData(ReviewThreadStatus.ByDesign, ThreadActionKind.Resolve)]
    [InlineData(ReviewThreadStatus.ByDesign, ThreadActionKind.Reopen)]
    public void Decisions_ignore_agent_actions_and_regressions(ReviewThreadStatus status, ThreadActionKind action)
    {
        var thread = Thread(status);
        var regressed = new HashSet<string>(["key"], StringComparer.Ordinal);

        Assert.Empty(ThreadTriage.Plan([thread], ["key"], [], text => text, regressed, "abc123def"));
        Assert.Empty(ThreadTriage.Plan([thread], ["key"],
            [new ThreadAction(thread.Id, action, "override")], text => text, regressed, "abc123def"));
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix)]
    [InlineData(ReviewThreadStatus.ByDesign)]
    public void Decisions_do_not_supply_resolve_commands(ReviewThreadStatus status)
        => Assert.Empty(ResolveCommandDetector.Scan([Thread(status)], Pr.CreatorId, null));

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, false)]
    [InlineData(ReviewThreadStatus.WontFix, true)]
    [InlineData(ReviewThreadStatus.ByDesign, false)]
    [InlineData(ReviewThreadStatus.ByDesign, true)]
    public void Resolve_gate_excludes_decisions_even_for_manual_or_deferred_work(ReviewThreadStatus status, bool requireCommand)
    {
        foreach (var watermark in new DateTimeOffset?[] { null, Now.AddMinutes(-1) })
        {
            Assert.Equal(ResolveGateDecision.NoNewComments,
                ResolveGate.Evaluate(Pr, [Thread(status)], watermark, authorAllowed: true,
                    requireCommand: requireCommand, creatorId: Pr.CreatorId));
            Assert.Equal(ResolveGateDecision.NoNewComments,
                ResolveGate.Evaluate(Pr, [Thread(status)], watermark, authorAllowed: true,
                    deferredThreadIds: new HashSet<int> { 1 }, requireCommand: requireCommand, creatorId: Pr.CreatorId));
        }
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix)]
    [InlineData(ReviewThreadStatus.ByDesign)]
    public async Task Resolve_gate_stage_does_not_clear_watermark_for_deferred_decisions(ReviewThreadStatus status)
    {
        var store = new FakeFindingStore();
        var previousRun = Guid.NewGuid();
        await store.SaveRunAsync(new ReviewRun(previousRun, Key, "head", ReviewKind.Full,
            Now.AddMinutes(-1), Now.AddMinutes(1), true, [], LastObservedCommentAt: Now,
            Pipeline: "Resolve"), CancellationToken.None);
        await store.SaveResolveActionsAsync(Key, previousRun,
            [Deferred(previousRun)], CancellationToken.None);
        var ctx = Context([Thread(status)]);
        ctx.Trigger = EnqueueTrigger.Discovery;

        await new ResolveGateStage(store, new HashSet<string>([Pr.CreatorId]), requireCommand: true)
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(Now, ctx.Resolve!.ResolveWatermark);
        Assert.Equal(ResolveGateDecision.NoNewComments.ToString(), ctx.TerminationReason);
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, false)]
    [InlineData(ReviewThreadStatus.WontFix, true)]
    [InlineData(ReviewThreadStatus.ByDesign, false)]
    [InlineData(ReviewThreadStatus.ByDesign, true)]
    public async Task Collector_excludes_decisions_including_deferred_commands(ReviewThreadStatus status, bool requireCommand)
    {
        var source = new FakePullRequestSource { Threads = [Thread(status)] };
        var store = new FakeFindingStore();
        var ctx = Context([]);
        var stage = new CollectCommentsStage(source, store, new HashSet<string>(), requireCommand: requireCommand);

        await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(ctx.Resolve!.ResolvableComments);

        var previousRun = Guid.NewGuid();
        await store.SaveResolveActionsAsync(Key, previousRun, [Deferred(previousRun)], CancellationToken.None);
        await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(ctx.Resolve.ResolvableComments);
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, "Duplicate", 0, null)]
    [InlineData(ReviewThreadStatus.ByDesign, "Duplicate", 0, null)]
    [InlineData(ReviewThreadStatus.WontFix, "NoMatch", 1, null)]
    [InlineData(ReviewThreadStatus.ByDesign, "NoMatch", 1, null)]
    [InlineData(ReviewThreadStatus.ByDesign, "Uncertain", 1, null)]
    [InlineData(ReviewThreadStatus.WontFix, "NoMatch", 0, ReviewThreadStatus.Fixed)]
    [InlineData(ReviewThreadStatus.ByDesign, "NoMatch", 0, ReviewThreadStatus.Closed)]
    [InlineData(ReviewThreadStatus.ByDesign, "Uncertain", 0, ReviewThreadStatus.Fixed)]
    [InlineData(ReviewThreadStatus.WontFix, "Duplicate", 0, ReviewThreadStatus.Fixed)]
    [InlineData(ReviewThreadStatus.ByDesign, "Duplicate", 0, ReviewThreadStatus.Closed)]
    public async Task Known_decision_keys_reach_semantic_comparison_without_losing_fixed_regressions(
        ReviewThreadStatus status, string comparison, int posts, ReviewThreadStatus? resolvedStatus)
    {
        var repo = Path.Combine(Path.GetTempPath(), "reviewforge-decision-candidate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            File.WriteAllText(Path.Combine(repo, "Bug.cs"), "return raw;\n");
            var key = ReviewForge.Core.Analysis.DedupeKey.Compute("general.other", "Bug.cs", "return raw;");
            var source = new FakePullRequestSource { Pr = Pr };
            var decision = new ReviewThread(1, key, status,
                [new ThreadComment(source.User.Id, "ReviewForge", true, "Original narrower claim at Bug.cs:1.", Now)],
                new ThreadAnchor("Bug.cs", 1, 1));
            source.Threads = [decision];
            if (resolvedStatus is { } resolved)
                source.Threads.Add(new ReviewThread(8, key, resolved,
                    [new ThreadComment(source.User.Id, "ReviewForge", true, "Newly reachable cross-tenant read at Bug.cs:1.", Now)],
                    new ThreadAnchor("Bug.cs", 1, 1)));
            var priorFinding = new StoredFinding(key, "general.other", "high", "Original impact", "Bug.cs", 1,
                resolvedStatus is not null ? 8 : 1, FindingJson: "{\"description\":\"Original impact\"}", Published: true);
            var store = new FakeFindingStore();
            using var ctx = Context(source.Threads.ToArray());
            ctx.RunKind = RunKind.Review;
            ctx.Fetch = ctx.Fetch with
            {
                CurrentUser = source.User,
                ChangedFileManifest = [new("Bug.cs", ChangedFileType.Edit)],
                PriorRun = new PriorRun(Key, "previous-head", Now, [key], [priorFinding]),
            };
            var diff = "diff --git a/Bug.cs b/Bug.cs\n--- a/Bug.cs\n+++ b/Bug.cs\n@@ -1 +1 @@\n-return old;\n+return raw;\n";
            ctx.Repository = ctx.Repository with { RepoDir = repo, DiffText = diff, Diff = ReviewForge.Core.Analysis.DiffIndex.Parse(diff) };
            var chat = new ScriptedChatClient(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?>
                {
                    ["ruleId"] = "general.other", ["title"] = "Current impact", ["severity"] = "high", ["category"] = "security",
                    ["description"] = comparison == "Duplicate" ? "Original narrower claim at Bug.cs:1." : "Newly reachable cross-tenant read at Bug.cs:1.",
                    ["snippet"] = "return raw;", ["filePath"] = "Bug.cs", ["startLine"] = 1,
                })),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Checked current reachability." })),
                ScriptedChatClient.Text(JsonSerializer.Serialize(new[] { new { key, verdict = "confirmed", likelihood = "plausible", reason = "Bug.cs:1" } })),
                ScriptedChatClient.Text(JsonSerializer.Serialize(new { key, status = comparison,
                    threadIds = comparison == "NoMatch" ? Array.Empty<int>() : new[] { 1 }, reason = "Compared the actual defect instance and impact." })));
            var factory = new FakeChatClientFactory(chat);
            var agent = new NativeReviewAgent(factory);

            await new ExecuteReasoningStage(agent, 24_000, 12_000, trivialDiffSkipEnabled: false).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            Assert.Equal(resolvedStatus is not null, Assert.Single(ctx.RequireResult().Findings).IsRegression);
            await new ValidateFindingsStage().ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new VerifyFindingsStage(agent, new() { Enabled = true }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new CompareFindingsStage(source, factory, ReviewForge.Core.Templates.ScribanTextTemplateRenderer.Default)
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance)
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance)
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

            var persisted = await store.GetRunAsync(ctx.RunId, TestContext.Current.CancellationToken);
            Assert.NotNull(persisted);
            Assert.True(persisted.Success);
            Assert.Equal(key, Assert.Single(persisted.Findings).DedupeKey);
            if (comparison == "Duplicate") Assert.Equal(priorFinding, persisted.Findings[0]);
            Assert.Equal(Enum.Parse<FindingComparisonStatus>(comparison), Assert.Single(persisted.FindingObservations!).Comparison!.Status);
            Assert.Equal(Enum.Parse<FindingComparisonStatus>(comparison), Assert.Single(ctx.Validation.AcceptedFindings).Comparison!.Status);
            Assert.Equal(posts, source.PostedFindings.Count);
            if (resolvedStatus is not null && comparison != "Duplicate")
            {
                Assert.Contains((8, ReviewThreadStatus.Active), source.StatusChanges);
                Assert.NotEmpty(source.Replies);
                Assert.All(source.Replies, reply => Assert.Equal(8, reply.ThreadId));
                Assert.Equal(ReviewThreadStatus.Active, source.Threads[1].Status);
            }
            else
            {
                Assert.Empty(source.Replies);
                Assert.Empty(source.StatusChanges);
            }
            Assert.Equal(resolvedStatus is not null, ctx.Reasoning.Collector.RegressedKeys.Contains(key));
            Assert.DoesNotContain(source.StatusChanges, change => change.ThreadId == 1);
            Assert.Equal(status, source.Threads[0].Status);
        }
        finally { Directory.Delete(repo, recursive: true); }
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, "wont-fix")]
    [InlineData(ReviewThreadStatus.ByDesign, "by-design")]
    public void Prior_memory_distinguishes_host_decisions(ReviewThreadStatus status, string outcome)
    {
        var finding = new StoredFinding("key", "rule", "high", "Finding", "src/A.cs", 1, 1);
        var prior = new PriorRun(Key, "head", Now, ["key"], [finding]);

        var memory = PriorReviewContextBuilder.Build(prior, [Thread(status)]);

        Assert.Contains($"[{outcome}] rule at src/A.cs:1", memory);
        Assert.DoesNotContain("[open]", memory);
    }

    private static ReviewThread Thread(ReviewThreadStatus status)
        => new(1, "key", status,
            [new ThreadComment(Pr.CreatorId, "Creator", false, "/resolve fix this", Now)],
            new ThreadAnchor("src/A.cs", 1, 1));

    private static ResolveAction Deferred(Guid run)
        => new(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.Deferred, null, true, Now.AddMinutes(1));

    private static ReviewContext Context(IReadOnlyList<ReviewThread> threads)
        => new(Key, Now.AddDays(1))
        {
            Fetch = new FetchOutcome { PullRequest = Pr, Threads = threads },
            RunKind = RunKind.Resolve,
            Trigger = EnqueueTrigger.Manual,
            Resolve = new ResolveState(),
        };
}

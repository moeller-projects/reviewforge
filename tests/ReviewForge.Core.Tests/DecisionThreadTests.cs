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

using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class DiscoveryDraftGateTests
{
    private static ReviewContext Context(EnqueueTrigger trigger = EnqueueTrigger.Discovery, bool draftPr = false)
    {
        var key = new PrKey("o", "p", "r", 1);
        return new(key, DateTimeOffset.UtcNow)
        {
            RunKind = RunKind.ReviewDraft, Trigger = trigger,
            Fetch = new() { PullRequest = new(1, "title", null, "head", "base", "url", draftPr, "author", "Author") },
        };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_drafts_bypass_draft_coverage_lookup_even_for_draft_prs(bool draftPr)
    {
        var store = new FakeFindingStore { ThrowOnCompletedDraftLookup = new InvalidOperationException("must not query") };
        using var ctx = Context(EnqueueTrigger.Manual, draftPr);

        await new ReviewGateStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.True(ctx.Gate!.ShouldReview);
        Assert.False(ctx.Terminated);
    }

    [Fact]
    public async Task Discovered_draft_pr_skips_before_querying_coverage()
    {
        var store = new FakeFindingStore { ThrowOnCompletedDraftLookup = new InvalidOperationException("must not query") };
        using var ctx = Context(draftPr: true);

        await new ReviewGateStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.True(ctx.Terminated);
        Assert.Equal("PR is a draft", ctx.TerminationReason);
    }

    [Fact]
    public async Task Completed_discovery_draft_skips_even_with_new_human_comments()
    {
        var store = new FakeFindingStore();
        using var ctx = Context();
        var now = DateTimeOffset.UtcNow;
        await store.SaveRunAsync(new(Guid.NewGuid(), ctx.Pr, "head", ReviewKind.Full,
            now.AddMinutes(-2), now.AddMinutes(-1), true, [], Pipeline: nameof(RunKind.ReviewDraft)),
            TestContext.Current.CancellationToken);
        ctx.Fetch = ctx.Fetch with
        {
            Threads = [new(42, null, ReviewThreadStatus.Active,
                [new ThreadComment("author", "Author", false, "new feedback", now)])],
        };

        await new ReviewGateStage(store, TimeProvider.System).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.False(ctx.Gate!.ShouldReview);
        Assert.True(ctx.Terminated);
        Assert.Equal("head already reviewed", ctx.TerminationReason);
    }

    [Fact]
    public async Task Coverage_lookup_failure_propagates_instead_of_allowing_a_duplicate_run()
    {
        var error = new InvalidOperationException("store unavailable");
        var store = new FakeFindingStore { ThrowOnCompletedDraftLookup = error };
        using var ctx = Context();

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReviewGateStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken));

        Assert.Same(error, actual);
        Assert.Null(ctx.Gate);
        Assert.False(ctx.Terminated);
    }

    [Fact]
    public async Task Cancelled_gate_does_not_decide_or_query_coverage()
    {
        var store = new FakeFindingStore { ThrowOnCompletedDraftLookup = new InvalidOperationException("must not query") };
        using var ctx = Context();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ReviewGateStage(store).ExecuteAsync(ctx, cts.Token));

        Assert.Null(ctx.Gate);
        Assert.False(ctx.Terminated);
    }
}

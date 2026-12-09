using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class PersistenceOrderingTests
{
    private static ReviewContext Context(FakePullRequestSource source, Guid? id = null) => new(new("o", "p", "r", 1), DateTimeOffset.UtcNow, id)
        { Fetch = new() { PullRequest = source.Pr } };

    [Fact]
    public async Task Begin_retry_does_not_replace_durable_data_or_completion()
    {
        var store = new FakeFindingStore(); var source = new FakePullRequestSource();
        using var ctx = Context(source);
        var original = new ReviewRun(ctx.RunId, ctx.Pr, source.Pr.SourceCommitSha, ReviewKind.FollowUp,
            ctx.StartedAt.AddMinutes(-1), DateTimeOffset.UtcNow, true, [], FindingObservations: []);
        await store.SaveRunAsync(original, CancellationToken.None);
        await new BeginRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(original, Assert.Single(store.Runs));
        Assert.Equal(original.StartedAt, ctx.StartedAt);
    }

    [Fact]
    public async Task Early_shell_does_not_freeze_classification_or_replace_original_start_on_retry()
    {
        var store = new FakeFindingStore(); var source = new FakePullRequestSource();
        using var original = Context(source);
        await new BeginRunStage(store).ExecuteAsync(original, CancellationToken.None);
        using var retry = Context(source, original.RunId);
        await new BeginRunStage(store).ExecuteAsync(retry, CancellationToken.None);
        retry.Classification = new() { Kind = ReviewKind.FollowUp };
        retry.FixCommentWatermark = original.StartedAt.AddTicks(-1);
        await new PersistRunStage(store).ExecuteAsync(retry, CancellationToken.None);
        var data = Assert.Single(store.Runs);
        Assert.Equal(original.StartedAt, data.StartedAt); Assert.Equal(ReviewKind.FollowUp, data.Kind);
        Assert.Equal(retry.FixCommentWatermark, data.LastObservedCommentAt);
        Assert.False(data.Success); Assert.Null(data.CompletedAt);
        await new CompleteReviewSourceStage(store).ExecuteAsync(retry, CancellationToken.None);
        Assert.True(Assert.Single(store.Runs).Success);
        Assert.Equal(data.StartedAt, Assert.Single(store.Runs).StartedAt);
    }

    [Fact]
    public async Task Source_completion_requires_data_and_matching_immutable_context()
    {
        var store = new FakeFindingStore(); var source = new FakePullRequestSource();
        using var ctx = Context(source);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CompleteReviewSourceStage(store).ExecuteAsync(ctx, CancellationToken.None));
        await new BeginRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CompleteReviewSourceStage(store).ExecuteAsync(ctx, CancellationToken.None));
        await new PersistRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        ctx.Fetch = ctx.Fetch with { PullRequest = source.Pr with { SourceCommitSha = "changed" } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => new BeginRunStage(store).ExecuteAsync(ctx, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PersistRunStage(store).ExecuteAsync(ctx, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CompleteReviewSourceStage(store).ExecuteAsync(ctx, CancellationToken.None));
        Assert.False(Assert.Single(store.Runs).Success);
    }

    [Theory]
    [InlineData(RunKind.Review, false)]
    [InlineData(RunKind.ReviewDraft, true)]
    [InlineData(RunKind.Resolve, true)]
    public async Task Persist_data_only_completes_readonly_draft_and_resolve(RunKind kind, bool completed)
    {
        var store = new FakeFindingStore(); using var ctx = Context(new()); ctx.RunKind = kind;
        await new BeginRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        await new PersistRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        var row = Assert.Single(store.Runs);
        Assert.Equal(completed, row.Success);
        Assert.Equal(completed, row.CompletedAt is not null);
        Assert.NotNull(row.FindingObservations);
        Assert.Equal(kind.ToString(), row.Pipeline);
    }
}

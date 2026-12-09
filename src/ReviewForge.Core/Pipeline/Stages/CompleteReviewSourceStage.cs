using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Source output and target binding have settled; completion never rebuilds their payload.</summary>
public sealed class CompleteReviewSourceStage(IFindingStore store, TimeProvider? clock = null) : IReviewStage
{
    public string Name => "complete-review-source";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var run = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source review data.");
        var frozen = ctx.FixContinuation?.Selection.SourceReview?.Run;
        if (run.Pr != ctx.Pr || run.HeadSha != ctx.RequirePullRequest().SourceCommitSha
            || run.Pipeline != ctx.RunKind.ToString() || run.FindingObservations is null
            || frozen is not null && run.StartedAt != frozen.StartedAt)
            throw new InvalidOperationException("Source review data conflicts with completion context.");
        if (ctx.FixContinuation is not null && store is IFixContinuationStore pendingStore)
        {
            var pending = await pendingStore.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Missing source checkpoint.");
            if (!pending.SourceDeliveriesComplete || pending.Progress[0].SourceSummaryThreadId is null)
                throw new InvalidOperationException("Source output remains pending.");
        }
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before source review completion");
        await store.CompleteRunAsync(run.Id, run.Pr, run.HeadSha, run.StartedAt,
            (clock ?? TimeProvider.System).GetUtcNow(), ct).ConfigureAwait(false);
        if (ctx.FixContinuation is not null && store is IFixContinuationStore checkpoints)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after source review completion");
            var checkpoint = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Missing source checkpoint.");
            ctx.FixContinuation = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision,
                checkpoint.Selection.Items[0].Key, checkpoint.Progress[0] with { SourceReviewPersisted = true }, ct).ConfigureAwait(false);
        }
        ctx.SourceReviewPersisted = true;
    }
}

using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Resume only frozen publication inputs, never the review model or its head gate.</summary>
public sealed class ResumeReviewSourceStage(IPullRequestSource source, IFindingStore store,
    IReadOnlyList<IReviewStage> publicationStages, TimeProvider? clock = null) : IReviewStage
{
    public string Name => "resume-review-source";
    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var checkpoints = store as IFixContinuationStore ?? throw new InvalidOperationException("Missing source checkpoint store.");
        var checkpoint = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source checkpoint.");
        ctx.FixContinuation = checkpoint;
        var frozen = checkpoint.Selection.SourceReview ?? throw new InvalidOperationException("Missing frozen source context.");
        var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
        var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before source publication recovery");
        if (user.Id != frozen.User.Id) throw new InvalidOperationException("Source publication identity changed; refusing another bot's evidence.");
        if (current.Id != ctx.Pr.PrId) throw new InvalidOperationException("PR identity changed.");
        if (checkpoint.Progress[0].SourceSuperseded
            || !string.Equals(current.SourceCommitSha, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase))
        {
            checkpoint = await ReconcileAttemptsAsync(ctx, checkpoint, ct).ConfigureAwait(false);
            checkpoint = await FixSelectionAbandonment.MarkAsync(store, checkpoint,
                ctx.PublishGuard!, sourceSuperseded: true, ct).ConfigureAwait(false);
            // Preserve all source findings/observations and publication flags, including accepted partial writes.
            var run = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false) ?? frozen.Run;
            if (run.Success && run.CompletedAt is not null)
                throw new InvalidOperationException("Completed source review cannot be superseded during publication recovery.");
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before superseded source persistence");
            await store.SaveRunAsync(run with { CompletedAt = (clock ?? TimeProvider.System).GetUtcNow(), Success = false }, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after superseded source persistence");
            ctx.FixContinuation = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision,
                checkpoint.Selection.Items[0].Key, checkpoint.Progress[0] with { SourceReviewPersisted = true }, ct).ConfigureAwait(false);
            return;
        }
        if (ctx.SourceReviewPersisted)
        {
            var delivery = new SourceReviewDelivery(source, store);
            foreach (var write in frozen.Writes)
                await delivery.ApplyAsync(ctx, write.Id, superseded: false, ct).ConfigureAwait(false);
            return;
        }
        foreach (var stage in publicationStages)
            await stage.ExecuteAsync(ctx, ct).ConfigureAwait(false);
    }

    private async Task<FixContinuation> ReconcileAttemptsAsync(ReviewContext ctx, FixContinuation checkpoint, CancellationToken ct)
    {
        var frozen = checkpoint.Selection.SourceReview!;
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var run = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before superseded source reconciliation");
        foreach (var row in run?.Findings.Where(f => f.PublicationAttempted && !f.Published) ?? [])
        {
            var intent = frozen.FindingTargets.GetValueOrDefault(row.DedupeKey)
                ?? checkpoint.Selection.Items.FirstOrDefault(i => i.Key == row.DedupeKey)?.SourceTarget
                ?? throw new InvalidOperationException("Attempted source finding lacks its frozen publication target.");
            var evidence = threads.SingleOrDefault(t => intent.Matches(t, row.DedupeKey, frozen.User)
                && (intent.ExistingThreadId is not null
                    ? t.Id == intent.ExistingThreadId && t.Comments.Any(c => c.IsBot && c.AuthorId == frozen.User.Id && c.Text == intent.UpdateBody)
                    : t.Comments[0].Text == intent.NewBody));
            if (evidence is null) throw new InvalidOperationException("Superseded source finding attempt is unobserved; reconciliation pending.");
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before superseded source finding confirmation");
            await store.MarkFindingPublishedAsync(ctx.RunId, row.DedupeKey, evidence.Id, ct).ConfigureAwait(false);
        }
        if (checkpoint.Progress[0] is { SourceSummaryAttempted: true, SourceSummaryThreadId: null } progress)
        {
            var evidence = threads.SingleOrDefault(t => t.Anchor is null && t.Comments.Count > 0
                && t.Comments[0].IsBot && t.Comments[0].AuthorId == frozen.User.Id && t.Comments[0].Text == frozen.SummaryBody)
                ?? throw new InvalidOperationException("Superseded source summary attempt is unobserved; reconciliation pending.");
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before superseded source summary confirmation");
            checkpoint = await ((IFixContinuationStore)store).AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision,
                checkpoint.Selection.Items[0].Key, progress with { SourceSummaryThreadId = evidence.Id }, ct).ConfigureAwait(false);
        }
        if (frozen.ThreadOperations.Count(op => op.Op != TriageOp.None) + frozen.CommandReplies.Length != frozen.Writes.Length)
            throw new InvalidOperationException("Frozen source operations lack delivery intents.");
        var delivery = new SourceReviewDelivery(source, store);
        foreach (var write in frozen.Writes)
            await delivery.ApplyAsync(ctx, write.Id, superseded: true, ct).ConfigureAwait(false);
        return (await ((IFixContinuationStore)store).GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
    }
}

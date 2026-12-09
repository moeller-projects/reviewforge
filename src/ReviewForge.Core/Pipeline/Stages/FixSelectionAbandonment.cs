using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Only positively unstarted selections can be abandoned when their pinned source is superseded.</summary>
internal static class FixSelectionAbandonment
{
    public static async Task<FixContinuation> MarkAsync(IFindingStore store, FixContinuation checkpoint,
        Func<bool> guard, bool sourceSuperseded, CancellationToken ct)
    {
        if (checkpoint.Progress.Any(p => p.Status is not (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred
                or FixContinuationStatus.Skipped or FixContinuationStatus.Failed)
                && !(!sourceSuperseded && checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion
                    && p.Status == FixContinuationStatus.Completed))
            || (await store.GetPushedFixesAsync(checkpoint.Selection.Pr!, checkpoint.Selection.RunId, ct).ConfigureAwait(false)).Count != 0)
            throw new InvalidOperationException("Started or canonical fix work requires authoritative recovery, not abandonment.");
        var checkpoints = (IFixContinuationStore)store;
        async Task Advance(string key, FixContinuationProgress next)
        {
            ct.ThrowIfCancellationRequested();
            if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(checkpoint.Selection.RunId, checkpoint.Revision, key, next, ct).ConfigureAwait(false);
        }
        if (sourceSuperseded && checkpoint.Selection.SourceReview is not null && !checkpoint.Progress[0].SourceSuperseded)
            await Advance(checkpoint.Selection.Items[0].Key, checkpoint.Progress[0] with { SourceSuperseded = true }).ConfigureAwait(false);
        foreach (var item in checkpoint.Selection.Items)
        {
            var index = checkpoint.Selection.Items.IndexOf(item);
            var progress = checkpoint.Progress[index];
            if (progress.IsTerminal) continue;
            if (progress.Status == FixContinuationStatus.BudgetDeferred)
            {
                await Advance(item.Key, progress with { Status = FixContinuationStatus.Selected, Outcome = null }).ConfigureAwait(false);
                progress = checkpoint.Progress[index];
            }
            await Advance(item.Key, progress with { Status = FixContinuationStatus.Failed,
                Outcome = "source branch changed before fixing" }).ConfigureAwait(false);
        }
        return checkpoint;
    }
}

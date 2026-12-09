using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Checkpoint-owned source replies and idempotent statuses, not fix preparation outcomes.</summary>
internal sealed class SourceReviewDelivery(IPullRequestSource source, IFindingStore store)
{
    public async Task ApplyAsync(ReviewContext ctx, string id, bool superseded, CancellationToken ct)
    {
        var checkpoints = store as IFixContinuationStore ?? throw new InvalidOperationException("Missing source delivery store.");
        var checkpoint = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source delivery checkpoint.");
        var frozen = checkpoint.Selection.SourceReview ?? throw new InvalidOperationException("Missing frozen source context.");
        var write = frozen.Writes.Single(w => w.Id == id);
        var index = Array.FindIndex(checkpoint.Progress[0].SourceDeliveries.ToArray(), d => d.Id == id);
        var delivery = checkpoint.Progress[0].SourceDeliveries[index];
        void Guard() => PublishGuardChecks.ThrowIfClaimLost(ctx, "during source delivery");
        async Task Save(FixSourceDelivery next)
        {
            Guard();
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, checkpoint.Selection.Items[0].Key,
                checkpoint.Progress[0] with { SourceDeliveries = checkpoint.Progress[0].SourceDeliveries.SetItem(index, next) }, ct).ConfigureAwait(false);
            delivery = next;
            ctx.FixContinuation = checkpoint;
            Guard();
        }
        async Task<ReviewThread?> Read()
        {
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            Guard();
            if (user.Id != frozen.User.Id) throw new InvalidOperationException("Source publication identity changed.");
            var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            Guard();
            return threads.SingleOrDefault(t => t.Id == write.ThreadId);
        }
        bool SameTarget(ReviewThread? thread) => thread is not null && thread.Anchor == write.Anchor
            && thread.DedupeKey == write.DedupeKey && thread.Comments.Count > 0 && FixSourceComment.From(thread.Comments[0]) == write.Root;
        bool SameHuman(ReviewThread thread) => FixSourceComment.From(thread.Comments.LastOrDefault(c => c.IsHuman)) == write.ExpectedHuman;
        async Task<bool> HeadMatches()
        {
            var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
            Guard();
            return current.Id == ctx.Pr.PrId && !current.IsDraft
                && string.Equals(current.SourceCommitSha, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase);
        }
        async Task Preflight()
        {
            if (!await HeadMatches().ConfigureAwait(false)) throw new InvalidOperationException("Source publication head changed.");
        }

        if (write.Body is not null && !delivery.ReplyDelivered && !delivery.ReplySuperseded)
        {
            var thread = await Read().ConfigureAwait(false);
            var observed = SameTarget(thread) && thread!.Comments.Any(c => c.IsBot && c.AuthorId == frozen.User.Id && c.Text == write.Body);
            if (observed)
                await Save(delivery with { ReplyAttempted = true, ReplyDelivered = true }).ConfigureAwait(false);
            else
            {
                if (delivery.ReplyAttempted) throw new InvalidOperationException("Source reply attempt is unobserved; reconciliation pending.");
                // A stale unstarted operation is skipped explicitly; ambiguity is never labelled delivered.
                if (superseded || !SameTarget(thread) || (id.StartsWith("triage-", StringComparison.Ordinal) && !SameHuman(thread!)))
                    await Save(delivery with { ReplySuperseded = true }).ConfigureAwait(false);
                else
                {
                    await Preflight().ConfigureAwait(false);
                    await Save(delivery with { ReplyAttempted = true }).ConfigureAwait(false);
                    await Preflight().ConfigureAwait(false);
                    thread = await Read().ConfigureAwait(false);
                    if (!SameTarget(thread) || (id.StartsWith("triage-", StringComparison.Ordinal) && !SameHuman(thread!)))
                        throw new InvalidOperationException("Source reply target changed after its attempt was recorded.");
                    await Preflight().ConfigureAwait(false);
                    Guard();
                    await source.ReplyToThreadAsync(ctx.Pr, write.ThreadId, write.Body, ct).ConfigureAwait(false);
                    Guard();
                    await Save(delivery with { ReplyDelivered = true }).ConfigureAwait(false);
                }
            }
        }
        if (write.Status is { } status && !delivery.StatusSettled)
        {
            var thread = await Read().ConfigureAwait(false);
            var headMatches = await HeadMatches().ConfigureAwait(false);
            if (superseded || !headMatches || !SameTarget(thread) || !SameHuman(thread!)
                || write.Root.Origin != ThreadCommentOrigin.Bot || write.Root.AuthorId != frozen.User.Id)
                await Save(delivery with { StatusSettled = true, StatusSuperseded = true }).ConfigureAwait(false);
            else if (thread!.Status == status)
                await Save(delivery with { StatusSettled = true }).ConfigureAwait(false);
            else
            {
                await Save(delivery with { StatusAttempted = true }).ConfigureAwait(false);
                // Awaited intent persistence is not permission to close a discussion that changed meanwhile.
                await Preflight().ConfigureAwait(false);
                thread = await Read().ConfigureAwait(false);
                if (!SameTarget(thread) || !SameHuman(thread!))
                    await Save(delivery with { StatusSettled = true, StatusSuperseded = true }).ConfigureAwait(false);
                else
                {
                    await Preflight().ConfigureAwait(false);
                    Guard();
                    await source.SetThreadStatusAsync(ctx.Pr, write.ThreadId, status, ct).ConfigureAwait(false);
                    Guard();
                    await Save(delivery with { StatusSettled = true }).ConfigureAwait(false);
                }
            }
        }
    }
}

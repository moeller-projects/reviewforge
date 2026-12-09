using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Checkpoint-owned source replies and idempotent statuses, not fix preparation outcomes.</summary>
internal sealed class SourceReviewDelivery(IPullRequestSource source, IFindingStore store)
{
    public async Task ApplyAsync(ReviewContext ctx, string id, bool superseded, CancellationToken ct)
    {
        var envelope = await store.GetSourcePublicationAsync(ctx.RunId, ct).ConfigureAwait(false);
        var checkpoints = store as IFixContinuationStore;
        var checkpoint = envelope is null && checkpoints is not null
            ? await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false) : null;
        var frozen = checkpoint?.Selection.SourceReview;
        var writes = envelope?.Snapshot.Writes ?? frozen?.Writes ?? throw new InvalidOperationException("Missing frozen source context.");
        var writer = envelope?.Snapshot.User.Id ?? frozen!.User.Id;
        var head = envelope?.Snapshot.Run.HeadSha ?? checkpoint!.Selection.HeadSha;
        var write = writes.Single(w => w.Id == id);
        var deliveries = envelope?.Progress.Deliveries ?? checkpoint!.Progress[0].SourceDeliveries.ToArray();
        var index = Array.FindIndex(deliveries, d => d.Id == id);
        var delivery = deliveries[index];
        void Guard() => PublishGuardChecks.ThrowIfClaimLost(ctx, "during source delivery");
        SourcePublicationEnvelope? reservation = null;
        async Task Save(FixSourceDelivery next, bool reserve = false)
        {
            Guard();
            if (envelope is not null)
            {
                var updated = envelope.Progress.Deliveries.ToArray(); updated[index] = next;
                envelope = await store.AdvanceSourcePublicationAsync(ctx.RunId, envelope.Revision,
                    envelope.Progress with { Deliveries = updated }, ct).ConfigureAwait(false);
                ctx.SourcePublication = envelope;
                if (reserve) reservation = envelope;
            }
            else
            {
                checkpoint = await checkpoints!.AdvanceFixContinuationAsync(ctx.RunId, checkpoint!.Revision, checkpoint.Selection.Items[0].Key,
                    checkpoint.Progress[0] with { SourceDeliveries = checkpoint.Progress[0].SourceDeliveries.SetItem(index, next) }, ct).ConfigureAwait(false);
                ctx.FixContinuation = checkpoint;
            }
            delivery = next;
            Guard();
        }
        async Task Confirm(Func<FixSourceDelivery, FixSourceDelivery> update)
        {
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var current = (await store.GetSourcePublicationAsync(ctx.RunId, audit.Token).ConfigureAwait(false))!;
            var updated = current.Progress.Deliveries.ToArray(); updated[index] = update(updated[index]);
            envelope = await store.AdvanceSourcePublicationAsync(ctx.RunId, current.Revision,
                current.Progress with { Deliveries = updated }, audit.Token).ConfigureAwait(false);
            delivery = envelope.Progress.Deliveries[index]; ctx.SourcePublication = envelope;
        }
        async Task<ReviewThread?> Read()
        {
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            Guard();
            if (user.Id != writer) throw new InvalidOperationException("Source publication identity changed.");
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
                && string.Equals(current.SourceCommitSha, head, StringComparison.OrdinalIgnoreCase);
        }
        async Task Preflight()
        {
            if (!await HeadMatches().ConfigureAwait(false)) throw new InvalidOperationException("Source publication head changed.");
        }

        if (write.Body is not null && !delivery.ReplyDelivered && !delivery.ReplySuperseded)
        {
            var thread = await Read().ConfigureAwait(false);
            var observed = !delivery.ReplyNotAttempted && SameTarget(thread) && thread!.Comments.Any(c => c.IsBot && c.AuthorId == writer && c.Text == write.Body);
            if (observed)
                await Save(delivery with { ReplyAttempted = true, ReplyDelivered = true }).ConfigureAwait(false);
            else
            {
                if (delivery.ReplyAttempted && (!delivery.ReplyNotAttempted || delivery.ReplyAttemptRevision == 0))
                    throw new InvalidOperationException("Source reply attempt is unobserved; reconciliation pending.");
                // A stale unstarted operation is skipped explicitly; ambiguity is never labelled delivered.
                if (superseded || !SameTarget(thread) || (id.StartsWith("triage-", StringComparison.Ordinal) && !SameHuman(thread!)))
                    await Save(delivery with { ReplySuperseded = true }).ConfigureAwait(false);
                else
                {
                    var externalStarted = false;
                    try
                    {
                        await Preflight().ConfigureAwait(false);
                        await Save(delivery with { ReplyAttempted = true, ReplyNotAttempted = false,
                            ReplyAttemptRevision = envelope?.Format == 2 ? checked(envelope.Revision + 1) : 0 }, reserve: true).ConfigureAwait(false);
                        await Preflight().ConfigureAwait(false);
                        thread = await Read().ConfigureAwait(false);
                        if (!SameTarget(thread) || (id.StartsWith("triage-", StringComparison.Ordinal) && !SameHuman(thread!)))
                            throw new InvalidOperationException("Source reply target changed after its attempt was recorded.");
                        await Preflight().ConfigureAwait(false);
                        Guard();
                        externalStarted = true;
                        await source.ReplyToThreadAsync(ctx.Pr, write.ThreadId, write.Body, ct).ConfigureAwait(false);
                        if (envelope is not null)
                            await Confirm(d => d with { ReplyDelivered = true }).ConfigureAwait(false);
                        Guard();
                        if (envelope is null) await Save(delivery with { ReplyDelivered = true }).ConfigureAwait(false);
                    }
                    catch when (reservation?.Format == 2 && !externalStarted)
                    {
                        // Never adopt a newer worker's reservation or receipt for local no-call cleanup.
                        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        var updated = reservation.Progress.Deliveries.ToArray();
                        updated[index] = updated[index] with { ReplyNotAttempted = true };
                        await store.AdvanceSourcePublicationAsync(ctx.RunId, reservation.Revision,
                            reservation.Progress with { Deliveries = updated }, audit.Token).ConfigureAwait(false);
                        throw;
                    }
                }
            }
        }
        if (write.Status is { } status && !delivery.StatusSettled)
        {
            var thread = await Read().ConfigureAwait(false);
            var headMatches = await HeadMatches().ConfigureAwait(false);
            if (write.Body is not null && !delivery.ReplyDelivered || superseded || !headMatches || !SameTarget(thread) || !SameHuman(thread!)
                || write.Root.Origin != ThreadCommentOrigin.Bot || write.Root.AuthorId != writer)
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
                    if (envelope is not null) await Confirm(d => d with { StatusSettled = true }).ConfigureAwait(false);
                    Guard();
                    if (envelope is null) await Save(delivery with { StatusSettled = true }).ConfigureAwait(false);
                }
            }
        }
    }
}

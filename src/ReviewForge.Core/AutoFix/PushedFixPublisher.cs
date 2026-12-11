using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.AutoFix;

/// <summary>Finishes missing announcements from durable, confirmed push records without posting duplicates.</summary>
internal sealed class PushedFixPublisher(IPullRequestSource source, IFindingStore store, ILogger logger)
{
    public async Task ReconcileAsync(ReviewContext ctx, PushedFix fix, CancellationToken ct,
        Action<bool>? announcementObserved = null)
    {
        var body = FixCommentFormatter.FormatCommittedFixReply(fix.CommitSha, fix.CommitSubject, fix.AiDrafted);
        var marker = FixCommentFormatter.CommittedFixLine(fix.CommitSha, fix.CommitSubject, fix.AiDrafted);
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var liveThreadId = threads
            .FirstOrDefault(t =>
                (t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
                && (t.Id == fix.ThreadId || t.DedupeKey == fix.DedupeKey))
            ?.Id;

        if (liveThreadId is null)
        {
            // Closed or missing threads use a keyed general comment so a crash retry converges.
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before reconciled fix comment");
            if (threads.Any(t => t.DedupeKey == fix.DedupeKey && AnnouncementExists(t, body, marker)))
            {
                announcementObserved?.Invoke(true);
                await MarkRepliedAsync(fix.Id).ConfigureAwait(false);
                return;
            }

            PublishGuardChecks.ThrowIfClaimLost(ctx, "before reconciled fix comment");
            await source.PostGeneralCommentAsync(ctx.Pr, body, fix.DedupeKey, ct).ConfigureAwait(false);
        }
        else
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before reconciled fix reply on thread {liveThreadId}");
            if (AnnouncementExists(threads.First(t => t.Id == liveThreadId.Value), body, marker))
            {
                logger.LogInformation(
                    "pushed fix {Key}: announcement already posted by the crashed run — marking replied", fix.DedupeKey);
                announcementObserved?.Invoke(true);
                await MarkRepliedAsync(fix.Id).ConfigureAwait(false);
                return;
            }

            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before reconciled fix reply on thread {liveThreadId}");
            await source.ReplyToThreadAsync(ctx.Pr, liveThreadId.Value, body, ct).ConfigureAwait(false);
            ReviewTelemetry.ThreadsReplied.Add(1);
        }

        // Record the external write before reply bookkeeping, which can fail independently.
        announcementObserved?.Invoke(false);
        await MarkRepliedAsync(fix.Id).ConfigureAwait(false);
        AutoFixTelemetry.AutoFixReconciledReplies.Add(1);
        logger.LogInformation(
            "pushed fix {Key} ({Sha}): reconciled missing reply from run {RunId}",
            fix.DedupeKey, fix.CommitSha, fix.RunId);
    }

    private async Task MarkRepliedAsync(int id)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.MarkPushedFixRepliedAsync(id, audit.Token).ConfigureAwait(false);
    }

    private static bool AnnouncementExists(ReviewThread thread, string body, string marker)
        => thread.Comments.Any(c =>
            c.IsBot
            && (string.Equals(c.Text.Trim(), body.Trim(), StringComparison.Ordinal)
                || c.Text.Contains(marker, StringComparison.Ordinal)));
}

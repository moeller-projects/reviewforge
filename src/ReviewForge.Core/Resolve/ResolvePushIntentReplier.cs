using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Resolve;

public sealed record ResolvePushIntentReplyProgress(int PostedReplies, int ObservedReplies, int Unresolved);

/// <summary>Reconciles only already-confirmed Resolve outcomes from their captured reply payload.</summary>
public static class ResolvePushIntentReplier
{
    public static async Task<ResolvePushIntentReplyProgress> ReplyAsync(
        ReviewContext ctx,
        ResolvePushIntent intent,
        IReadOnlyList<ReviewThread> threads,
        IPullRequestSource source,
        IFindingStore store,
        bool setFixedStatus,
        ILogger? logger,
        CancellationToken ct)
    {
        if (intent.ConfirmedAt is null) return new(0, 0, 1);
        var byId = threads.ToDictionary(thread => thread.Id);
        var posted = 0;
        var observed = 0;
        var unresolved = 0;
        foreach (var action in intent.Actions)
        {
            if (intent.RepliedThreadIds.Contains(action.ThreadId)) continue;
            if (!byId.TryGetValue(action.ThreadId, out var thread))
            {
                unresolved++;
                logger?.LogWarning("resolve push-intent thread {ThreadId} is missing; run={RunId}", action.ThreadId, intent.RunId);
                continue;
            }

            var isObserved = thread.Comments.Any(comment => comment.IsBot
                && string.Equals(comment.Text, action.ReplyText, StringComparison.Ordinal));
            if (isObserved)
            {
                observed++;
            }
            else
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, $"before recovered resolve reply on thread {action.ThreadId}");
                await source.ReplyToThreadAsync(ctx.Pr, action.ThreadId, action.ReplyText, ct).ConfigureAwait(false);
                posted++;
            }

            if (setFixedStatus && action.Outcome == ResolutionOutcome.Fixed && thread.DedupeKey is not null
                && !thread.IsDecision && thread.Status != ReviewThreadStatus.Fixed)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, $"before recovered resolve status on thread {action.ThreadId}");
                await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
            }

            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.MarkResolvePushIntentReplyPostedAsync(ctx.Pr, intent.RunId, action.ThreadId, audit.Token)
                .ConfigureAwait(false);
            var tags = new TagList { {"outcome", action.Outcome.ToString().ToLowerInvariant()} };
            if (isObserved) ResolveTelemetry.ResolveRepliesDeduped.Add(1, tags);
            else ResolveTelemetry.ResolveRepliesPosted.Add(1, tags);
            logger?.LogDebug("resolve push-intent reply {Result}: thread={ThreadId}, run={RunId}",
                isObserved ? "observed" : "posted", action.ThreadId, intent.RunId);
        }

        if (!intent.SummaryPosted)
        {
            var summaryKey = $"resolve-{intent.RunId:D}";
            var summary = threads.FirstOrDefault(thread => thread.DedupeKey == summaryKey);
            int summaryThreadId;
            var summaryObserved = summary is not null;
            if (summary is not null && summary.Comments.Any(comment => comment.IsBot
                && string.Equals(comment.Text, intent.SummaryText, StringComparison.Ordinal)))
            {
                summaryThreadId = summary.Id;
            }
            else if (summary is not null)
            {
                unresolved++;
                logger?.LogWarning("resolve push-intent summary {RunId} exists with different content; leaving it unresolved", intent.RunId);
                return new(posted, observed, unresolved);
            }
            else
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before recovered resolve summary");
                summaryThreadId = await source.PostGeneralCommentAsync(ctx.Pr, intent.SummaryText, summaryKey, ct)
                    .ConfigureAwait(false);
            }

            if (intent.CloseSummary && summary?.Status != ReviewThreadStatus.Closed)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before closing recovered resolve summary");
                await source.SetThreadStatusAsync(ctx.Pr, summaryThreadId, ReviewThreadStatus.Closed, ct)
                    .ConfigureAwait(false);
            }

            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.MarkResolvePushIntentSummaryPostedAsync(ctx.Pr, intent.RunId, audit.Token).ConfigureAwait(false);
            if (summaryObserved) observed++;
            else posted++;
        }

        return new(posted, observed, unresolved);
    }
}

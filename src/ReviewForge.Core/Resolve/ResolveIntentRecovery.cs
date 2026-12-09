using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Resolve;

internal static class ResolveIntentRecovery
{
    public static bool IsManaged(ResolveAction action) => action.ReplyText?.Contains(
        $"<!-- reviewforge-resolve:{action.RunId:N} -->", StringComparison.Ordinal) == true;

    public static async Task ReconcileAsync(ReviewContext ctx, IFindingStore store, CancellationToken ct)
    {
        var actions = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        foreach (var group in actions.Where(a => a.Outcome == ResolutionOutcome.Fixed && IsManaged(a))
                     .GroupBy(a => a.RunId).Where(group => group.Any(action => !action.ReplyPosted)))
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before canonical resolve recovery read");
            var rows = await store.GetPushedFixesAsync(ctx.Pr, group.Key, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after canonical resolve recovery read");
            if (rows.Count != 0)
            {
                if (rows.Count != group.Count() || rows.Any(row => string.IsNullOrWhiteSpace(row.CommitSha)
                    || (row.ReplyPosted && !row.Pushed) || !group.Any(action =>
                    row.RunId == action.RunId && row.DedupeKey == $"resolve:{action.ThreadId}"
                    && row.ThreadId == action.ThreadId && row.CommitSha == action.CommitSha))
                    || rows.Select(row => row.DedupeKey).Distinct(StringComparer.Ordinal).Count() != rows.Count)
                    throw new InvalidOperationException("Canonical resolve batch conflicts with durable actions.");
                continue;
            }
            // Atomic intent precedes push; pending actions protect these rows from retention.
            // Attempted/confirmed replies are never reinterpreted from absent intent.
            if (group.Any(a => a.ReplyAttempted || a.ReplyPosted || string.IsNullOrWhiteSpace(a.CommitSha))) continue;
            var failures = group.Select(action => action with
            {
                Outcome = ResolutionOutcome.PushFailed,
                ReplyText = ResolveReplyFormatter.Format(ctx, action with { Outcome = ResolutionOutcome.PushFailed })
                    + $"\n\n<!-- reviewforge-resolve:{action.RunId:N} -->"
            }).ToArray();
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before persisting no-intent resolve recovery");
            await store.SaveResolveActionsAsync(ctx.Pr, group.Key, failures, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after persisting no-intent resolve recovery");
        }
    }
}

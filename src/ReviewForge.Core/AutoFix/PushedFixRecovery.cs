using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.AutoFix;

/// <summary>Confirms crash-orphaned push intents using remote ancestry, never by retrying a push.</summary>
internal sealed class PushedFixRecovery(IGitOps git, IFindingStore store, string? pat)
{
    public async Task ConfirmReachableAsync(ReviewContext ctx, CancellationToken ct)
    {
        var intents = await store.GetUnconfirmedPushedFixesAsync(ctx.Pr, ct).ConfigureAwait(false);
        if (intents.Count == 0) return;
        var pr = ctx.RequirePullRequest();
        const string prefix = "refs/heads/";
        if (pr.SourceRefName is not { } sourceRef || !sourceRef.StartsWith(prefix, StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(sourceRef[prefix.Length..])) return;

        PublishGuardChecks.ThrowIfClaimLost(ctx, "before push-intent recovery");
        var reachable = await git.GetCommitsOnRemoteBranchAsync(ctx.RequireRepoDir(), pr.CloneUrl,
            sourceRef[prefix.Length..], intents.Select(f => f.CommitSha).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            pat, ct).ConfigureAwait(false);
        foreach (var run in intents.GroupBy(f => f.RunId))
        {
            // A missing commit can mean a later force-push, not a rejected original push.
            if (!run.All(f => reachable.Contains(f.CommitSha))) continue;
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before confirming recovered push");
            await store.ConfirmPushedFixesAsync(ctx.Pr, run.Key, ct).ConfigureAwait(false);
        }
    }
}

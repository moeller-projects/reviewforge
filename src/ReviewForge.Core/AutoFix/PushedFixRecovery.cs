using Microsoft.Extensions.Logging;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.AutoFix;

/// <summary>Observed recovery progress, retained even when a later operation fails.</summary>
public sealed class PushedFixRecoveryOutcome(int unresolved)
{
    public int ConfirmedIntents { get; set; }
    public int PostedReplies { get; set; }
    public int ObservedReplies { get; set; }
    /// <summary>Fixes without a successfully posted or already-observed announcement.</summary>
    public int Unresolved { get; set; } = unresolved;
}

/// <summary>Confirms crash-orphaned push intents using remote ancestry, never by retrying a push.</summary>
public sealed class PushedFixRecovery(IGitOps git, IFindingStore store, string? pat)
{
    /// <summary>Recovery-only entry point: no reasoning, edits, commits, pushes or new run rows.</summary>
    public async Task RecoverAndReplyAsync(ReviewContext ctx, IPullRequestSource source, ILogger logger, CancellationToken ct,
        PushedFixRecoveryOutcome? outcome = null)
    {
        await ConfirmReachableAsync(ctx, ct, outcome).ConfigureAwait(false);
        var publisher = new PushedFixPublisher(source, store, logger);
        foreach (var fix in await store.GetUnrepliedPushedFixesAsync(ctx.Pr, ct).ConfigureAwait(false))
        {
            var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
            var expected = ctx.RequirePullRequest().SourceCommitSha;
            if (!string.Equals(current.SourceCommitSha, expected, StringComparison.OrdinalIgnoreCase))
                throw new PrHeadChangedException(expected, current.SourceCommitSha);
            await publisher.ReconcileAsync(ctx, fix, ct, observed =>
            {
                if (outcome is null) return;
                if (observed) outcome.ObservedReplies++;
                else outcome.PostedReplies++;
                outcome.Unresolved--;
            }).ConfigureAwait(false);
        }
    }

    public async Task ConfirmReachableAsync(ReviewContext ctx, CancellationToken ct, PushedFixRecoveryOutcome? outcome = null)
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
            if (outcome is not null) outcome.ConfirmedIntents += run.Count();
        }
    }
}

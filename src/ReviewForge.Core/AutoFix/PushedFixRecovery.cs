using Microsoft.Extensions.Logging;
using ReviewForge.Core.Commits;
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
            if (GuardedPush.IsManaged(fix)) continue;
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

        var push = new GuardedPush(git, store, pat);
        foreach (var run in intents.GroupBy(f => f.RunId))
        {
            if (await push.ConfirmReachableAsync(ctx.Pr, run.Key, ctx.RequireRepoDir(), pr.CloneUrl,
                    sourceRef[prefix.Length..], () => ctx.PublishGuard?.Invoke() ?? true, ct).ConfigureAwait(false)
                && outcome is not null) outcome.ConfirmedIntents += run.Count();
        }
    }
}

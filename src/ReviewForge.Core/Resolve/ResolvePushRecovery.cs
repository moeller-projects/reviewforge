using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Resolve;

public sealed class ResolvePushRecoveryOutcome(int unresolved)
{
    public int ConfirmedIntents { get; set; }
    public int PostedReplies { get; set; }
    public int ObservedReplies { get; set; }
    public int Unresolved { get; set; } = unresolved;
}

/// <summary>Confirms Resolve push attempts by remote ancestry and replies from captured data;
/// it never invokes the agent, edits files, creates commits, or pushes.</summary>
public sealed class ResolvePushRecovery(IGitOps git, IFindingStore store, string? pat, TimeProvider? clock = null)
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    public async Task RecoverAndReplyAsync(
        ReviewContext ctx,
        IPullRequestSource source,
        bool setFixedStatus,
        ILogger? logger,
        CancellationToken ct,
        ResolvePushRecoveryOutcome? outcome = null)
    {
        outcome ??= new ResolvePushRecoveryOutcome(0);
        await ConfirmReachableAsync(ctx, ct, outcome).ConfigureAwait(false);
        var intents = await store.GetUnrepliedResolvePushIntentsAsync(ctx.Pr, ct).ConfigureAwait(false);
        if (intents.Count > 0)
        {
            var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            foreach (var intent in intents)
            {
                var progress = await ResolvePushIntentReplier.ReplyAsync(ctx, intent, threads, source, store,
                    setFixedStatus, logger, ct).ConfigureAwait(false);
                outcome.PostedReplies += progress.PostedReplies;
                outcome.ObservedReplies += progress.ObservedReplies;
            }
        }

        var unknown = await store.GetUnconfirmedResolvePushIntentsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var unreplied = await store.GetUnrepliedResolvePushIntentsAsync(ctx.Pr, ct).ConfigureAwait(false);
        outcome.Unresolved = unknown.Count + unreplied.Count;
    }

    public async Task ConfirmReachableAsync(
        ReviewContext ctx,
        CancellationToken ct,
        ResolvePushRecoveryOutcome? outcome = null)
    {
        var intents = await store.GetUnconfirmedResolvePushIntentsAsync(ctx.Pr, ct).ConfigureAwait(false);
        if (intents.Count == 0) return;
        var pr = ctx.RequirePullRequest();
        foreach (var branchGroup in intents.GroupBy(intent => intent.BranchName, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(branchGroup.Key)) continue;
            var commitShas = branchGroup.SelectMany(intent => intent.CommitShas)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var reachable = await git.GetCommitsOnRemoteBranchAsync(ctx.RequireRepoDir(), pr.CloneUrl,
                branchGroup.Key, commitShas, pat, ct).ConfigureAwait(false);
            foreach (var intent in branchGroup)
            {
                // Missing ancestry can be a later force-push, not proof the push was rejected.
                if (!intent.CommitShas.All(reachable.Contains)) continue;
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before confirming recovered Resolve push");
                using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await store.ConfirmResolvePushIntentAsync(ctx.Pr, intent.RunId, _Clock.GetUtcNow(), audit.Token)
                    .ConfigureAwait(false);
                if (outcome is not null) outcome.ConfirmedIntents++;
            }
        }
    }
}

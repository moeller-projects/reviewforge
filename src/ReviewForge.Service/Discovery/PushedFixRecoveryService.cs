using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

/// <summary>Completes durable fix outcomes before discovery gates suppress the bot's own head.</summary>
public sealed class PushedFixRecoveryService(
    IFindingStore store,
    IPullRequestSource source,
    IGitOps git,
    RepoCheckoutPool pool,
    InFlightClaims claims,
    PushCredentials credentials,
    ILogger<PushedFixRecoveryService> logger)
{
    public async Task TryRecoverAsync(PrKey pr, CancellationToken ct)
    {
        if ((await store.GetUnconfirmedPushedFixesAsync(pr, ct).ConfigureAwait(false)).Count == 0
            && (await store.GetUnrepliedPushedFixesAsync(pr, ct).ConfigureAwait(false)).Count == 0) return;
        var claimId = Guid.NewGuid();
        if (!claims.TryClaim(pr, claimId, out _)) return;
        using var heartbeatStop = new CancellationTokenSource();
        var heartbeat = new ClaimHeartbeat(claims, pr, claimId, claims.Ttl / 3).RunUntilCancelled(heartbeatStop.Token);
        using var ctx = new ReviewContext(pr, DateTimeOffset.UtcNow, claimId)
        {
            PublishGuard = () => claims.IsHeldBy(pr, claimId),
        };
        try
        {
            var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            ctx.Fetch = ctx.Fetch with { PullRequest = current };
            var checkout = await pool.AcquirePrivateAsync(claimId, pr.RepositoryId, current.CloneUrl,
                current.TargetCommitSha, current.SourceCommitSha, ct).ConfigureAwait(false);
            ctx.RepoLease = checkout;
            ctx.Repository = ctx.Repository with { RepoDir = checkout.Path };
            await new PushedFixRecovery(git, store, credentials.Pat)
                .RecoverAndReplyAsync(ctx, source, logger, ct).ConfigureAwait(false);
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            claims.Release(pr, claimId);
        }
    }
}

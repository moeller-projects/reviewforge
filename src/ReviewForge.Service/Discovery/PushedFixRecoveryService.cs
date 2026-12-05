using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

/// <summary>Recovery is independent of new-review eligibility; failures retain observed progress.</summary>
public sealed record PrRecovery(PrKey Pr, string Status, PushedFixRecoveryOutcome Outcome, string? Error = null);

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
    public async Task<PrRecovery?> TryRecoverAsync(PrKey pr, CancellationToken ct)
    {
        var outcome = new PushedFixRecoveryOutcome(0);
        var claimId = Guid.NewGuid();
        var claimed = false;
        using var heartbeatStop = new CancellationTokenSource();
        Task? heartbeat = null;
        try
        {
            var intents = await store.GetUnconfirmedPushedFixesAsync(pr, ct).ConfigureAwait(false);
            var unreplied = await store.GetUnrepliedPushedFixesAsync(pr, ct).ConfigureAwait(false);
            var pending = intents.Concat(unreplied).Select(f => f.Id).Distinct().Count();
            if (pending == 0) return null;
            outcome = new PushedFixRecoveryOutcome(pending);
            claimed = claims.TryClaim(pr, claimId, out _);
            if (!claimed) return new(pr, "busy", outcome);
            heartbeat = new ClaimHeartbeat(claims, pr, claimId, claims.Ttl / 3).RunUntilCancelled(heartbeatStop.Token);
            // The previous owner may have finished between the initial read and our claim.
            intents = await store.GetUnconfirmedPushedFixesAsync(pr, ct).ConfigureAwait(false);
            unreplied = await store.GetUnrepliedPushedFixesAsync(pr, ct).ConfigureAwait(false);
            outcome = new PushedFixRecoveryOutcome(intents.Concat(unreplied).Select(f => f.Id).Distinct().Count());
            if (outcome.Unresolved == 0) return null;
            using var ctx = new ReviewContext(pr, DateTimeOffset.UtcNow, claimId)
            {
                PublishGuard = () => claims.IsHeldBy(pr, claimId),
            };
            var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            ctx.Fetch = ctx.Fetch with { PullRequest = current };
            var checkout = await pool.AcquirePrivateAsync(claimId, pr.RepositoryId, current.CloneUrl,
                current.TargetCommitSha, current.SourceCommitSha, ct).ConfigureAwait(false);
            ctx.RepoLease = checkout;
            ctx.Repository = ctx.Repository with { RepoDir = checkout.Path };
            await new PushedFixRecovery(git, store, credentials.Pat)
                .RecoverAndReplyAsync(ctx, source, logger, ct, outcome).ConfigureAwait(false);
            return new(pr, outcome.Unresolved == 0 ? "completed" : "unresolved", outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "push recovery {Pr} failed: {Confirmed} confirmed intents, {Posted} posted replies, {Observed} observed replies, {Unresolved} unresolved",
                pr, outcome.ConfirmedIntents, outcome.PostedReplies, outcome.ObservedReplies, outcome.Unresolved);
            return new(pr, "failed", outcome, ex.GetType().Name);
        }
        finally
        {
            await heartbeatStop.CancelAsync().ConfigureAwait(false);
            if (heartbeat is not null) await heartbeat.ConfigureAwait(false);
            if (claimed) claims.Release(pr, claimId);
        }
    }
}

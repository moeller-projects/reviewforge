using System.Collections.Concurrent;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

public sealed record ResolvePushPrRecovery(
    PrKey Pr, string Status, ResolvePushRecoveryOutcome Outcome, string? Error = null);

/// <summary>Recovers stored Resolve attempts independently of new-work eligibility.</summary>
public sealed class ResolvePushRecoveryService(
    IFindingStore store,
    IPullRequestSource source,
    IGitOps git,
    RepoCheckoutPool pool,
    InFlightClaims claims,
    PushCredentials credentials,
    ResolveOptions options,
    ILogger<ResolvePushRecoveryService> logger,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;

    /// <summary>Pages all pending PRs, including those absent from open inventory; each recovery owns its claim.</summary>
    public async Task<IReadOnlyList<ResolvePushPrRecovery>> RecoverPendingAsync(int maxConcurrency, CancellationToken ct)
    {
        const int pageSize = 100;
        var recovered = new ConcurrentQueue<ResolvePushPrRecovery>();
        PrKey? after = null;
        while (true)
        {
            var page = await store.GetPendingResolvePushIntentPrsAsync(after, pageSize, ct).ConfigureAwait(false);
            if (page.Count == 0) break;
            await Parallel.ForEachAsync(page, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Max(1, maxConcurrency), CancellationToken = ct,
            }, async (pr, token) =>
            {
                var result = await TryRecoverAsync(pr, token).ConfigureAwait(false);
                if (result is not null) recovered.Enqueue(result);
            }).ConfigureAwait(false);
            after = page[^1];
        }
        return recovered.ToArray();
    }

    public async Task<ResolvePushPrRecovery?> TryRecoverAsync(PrKey pr, CancellationToken ct)
    {
        var outcome = new ResolvePushRecoveryOutcome(0);
        var claimId = Guid.NewGuid();
        var claimed = false;
        try
        {
            var pending = await GetPendingCountAsync(pr, ct).ConfigureAwait(false);
            if (pending == 0) return null;
            outcome.Unresolved = pending;
            claimed = claims.TryClaim(pr, claimId, out _);
            if (!claimed) return new(pr, "busy", outcome);

            pending = await GetPendingCountAsync(pr, ct).ConfigureAwait(false);
            outcome.Unresolved = pending;
            if (pending == 0) return null;

            using var ctx = new ReviewContext(pr, _Clock.GetUtcNow(), claimId)
            {
                RunKind = RunKind.Resolve,
                PublishGuard = () => claims.IsHeldBy(pr, claimId, claimId),
            };
            var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            ctx.Fetch = ctx.Fetch with { PullRequest = current };
            var checkout = await pool.AcquirePrivateAsync(claimId, pr.RepositoryId, current.CloneUrl,
                current.TargetCommitSha, current.SourceCommitSha, ct).ConfigureAwait(false);
            ctx.RepoLease = checkout;
            ctx.Repository = ctx.Repository with { RepoDir = checkout.Path };
            await new ResolvePushRecovery(git, store, credentials.Pat, _Clock)
                .RecoverAndReplyAsync(ctx, source, options.SetFixedStatus, logger, ct, outcome).ConfigureAwait(false);
            return new(pr, outcome.Unresolved == 0 ? "completed" : "unresolved", outcome);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Resolve push recovery {Pr} failed: {Confirmed} confirmed intents, {Posted} posted replies, {Observed} observed replies, {Unresolved} unresolved",
                pr, outcome.ConfirmedIntents, outcome.PostedReplies, outcome.ObservedReplies, outcome.Unresolved);
            return new(pr, "failed", outcome, ex.GetType().Name);
        }
        finally
        {
            if (claimed) claims.Release(pr, claimId);
        }
    }

    private async Task<int> GetPendingCountAsync(PrKey pr, CancellationToken ct)
        => (await store.GetUnconfirmedResolvePushIntentsAsync(pr, ct).ConfigureAwait(false)).Count
           + (await store.GetUnrepliedResolvePushIntentsAsync(pr, ct).ConfigureAwait(false)).Count;
}

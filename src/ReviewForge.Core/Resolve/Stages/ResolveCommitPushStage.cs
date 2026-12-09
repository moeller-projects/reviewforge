using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Commits;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.Resolve.Stages;

public sealed class ResolveCommitPushStage(
    IGitOps git,
    IFindingStore store,
    ResolveCommitGranularity commitGranularity,
    string authorName,
    string authorEmail,
    string? pat = null,
    ILogger<ResolveCommitPushStage>? logger = null,
    TimeProvider? clock = null) : IReviewStage
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    public string Name => "resolve-commit-push";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        var previous = await store.GetResolveActionsAsync(ctx.Pr, resolve.ResolvableComments.Select(c => c.ThreadId).ToArray(), ct).ConfigureAwait(false);
        if (previous.Any(action => !action.ReplyPosted && action.RunId != ctx.RunId))
            throw new InvalidOperationException("Reconcile the previous run's pending resolve outcome before replacing it.");
        var canonical = await store.GetPushedFixesAsync(ctx.Pr, ctx.RunId, ct).ConfigureAwait(false);
        if (canonical.Count != 0) throw new InvalidOperationException("Recover this run's canonical push intent; never recommit or repush it.");
        var applied = resolve.AppliedResolutions.ToArray();
        logger?.LogDebug("resolve publish starting: appliedResolutions={AppliedResolutionCount}, commitGranularity={CommitGranularity}",
            applied.Length, commitGranularity);
        if (applied.Length > 0)
        {
            var pr = ctx.RequirePullRequest();
            if (pr.SourceRefName is not { } refName || !refName.StartsWith("refs/heads/", StringComparison.Ordinal))
            {
                resolve.ResolutionOutcomes = resolve.ResolutionOutcomes.ToDictionary(
                    item => item.Key,
                    item => item.Value == ResolutionOutcome.Fixed ? ResolutionOutcome.OutOfScope : item.Value);
                var details = resolve.ResolutionDetails.ToDictionary(pair => pair.Key, pair => pair.Value);
                foreach (var item in applied)
                    details[item.ThreadId] = ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new { Status = "missing-branch" });
                resolve.ResolutionDetails = details;
                resolve.AppliedResolutions = [];
                logger?.LogDebug("resolve publish skipped: invalid source branch reference");
                logger?.LogWarning("resolve push unavailable: source ref is missing or not a branch for {Pr}", ctx.Pr);
            }
            else
            {
                await CommitAndPushAsync(ctx, applied, pr, refName["refs/heads/".Length..], ct).ConfigureAwait(false);
            }
        }

        await PersistActionsAsync(ctx, ct).ConfigureAwait(false);
    }

    private async Task CommitAndPushAsync(ReviewContext ctx, AppliedResolution[] applied, PullRequest pr, string branch, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before resolve commit");
        var expectedLocal = pr.SourceCommitSha;
        await CheckLocalAsync(ctx, expectedLocal, ct).ConfigureAwait(false);
        var single = commitGranularity == ResolveCommitGranularity.Single;
        var groups = single
            ? [applied]
            : applied.GroupBy(r => string.Join("\0", r.Files.Order(RepoPath.PathComparer)), StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.ToArray()).ToArray();
        logger?.LogDebug("resolve commit groups: groupCount={GroupCount}, singleCommit={SingleCommit}", groups.Length, single);
        var intentAttempted = false;
        try
        {
            foreach (var group in groups)
            {
                await CheckLocalAsync(ctx, expectedLocal, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before each resolve commit");
                var representative = group[0];
                var verdict = resolve.ThreadVerdicts.FirstOrDefault(v => v.ThreadId == representative.ThreadId);
                var threadIds = group.Select(r => r.ThreadId).Order().ToArray();
                var message = ConventionalCommitBuilder.BuildResolve(
                    ctx.RunId, ctx.Pr.PrId, representative.ThreadId, verdict?.Category ?? "bug",
                    representative.Files[0], representative.Rationale, verdict?.Evidence ?? string.Empty, threadIds);
                var paths = single ? group.SelectMany(r => r.Files).Distinct(RepoPath.PathComparer).ToArray() : representative.Files;
                var sha = await git.CommitAsync(ctx.RequireRepoDir(), message, authorName, authorEmail, paths, ct).ConfigureAwait(false);
                expectedLocal = sha;
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve commit");
                var subject = ConventionalCommitBuilder.SubjectOf(message);
                logger?.LogDebug("resolve commit created: threadCount={ThreadCount}, fileCount={FileCount}",
                    threadIds.Length, paths.Count);
                for (var i = 0; i < applied.Length; i++)
                {
                    if (threadIds.Contains(applied[i].ThreadId))
                        applied[i] = applied[i] with {CommitSha = sha, CommitSubject = subject};
                }
            }

            resolve.AppliedResolutions = applied;
            // Freeze the full resolve-specific body before any push; recovery never needs an agent.
            await PersistActionsAsync(ctx, ct).ConfigureAwait(false);
            var push = new GuardedPush(git, store, pat);
            var rows = applied.Select(item => new PushedFix(0, ctx.RunId, $"resolve:{item.ThreadId}",
                item.CommitSha!, item.CommitSubject!, item.ThreadId, false, true, false, default)).ToArray();
            intentAttempted = true;
            await push.SaveIntentAsync(ctx.Pr, ctx.RunId, rows, () => CommitGuard(ctx), ct).ConfigureAwait(false);
            await push.PushAsync(ctx.Pr, ctx.RunId, ctx.RequireRepoDir(), pr.CloneUrl, branch, pr.SourceCommitSha,
                () => CommitGuard(ctx), ct, expectedLocal).ConfigureAwait(false);
        }
        catch (PrHeadChangedException)
        {
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", "pin"}});
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await PersistPushFailureAsync(ctx, applied, audit.Token, rejected: true).ConfigureAwait(false);
            }
            catch (Exception error) { logger?.LogWarning(error, "Failed to persist definite resolve rejection"); }
            throw;
        }
        catch
        {
            // A failed save response is not proof of absent intent; read durable state.
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                if (intentAttempted)
                    await ResolveIntentRecovery.ReconcileAsync(ctx, store, audit.Token).ConfigureAwait(false);
                else
                    await PersistPushFailureAsync(ctx, applied, audit.Token).ConfigureAwait(false);
            }
            catch (Exception error) { logger?.LogWarning(error, "Failed to reconcile pre-push resolve failure"); }
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", "unknown"}});
            throw;
        }

        logger?.LogDebug("resolve publish completed: pushedGroups={GroupCount}", groups.Length);
        ResolveTelemetry.ResolveCommitsPushed.Add(groups.Length);
        resolve.AppliedResolutions = applied;
    }

    private static bool CommitGuard(ReviewContext ctx) => (ctx.PublishGuard?.Invoke() ?? true)
        && ctx.RepoLease is RepoCheckout { IsDisposed: false } checkout
        && checkout.PrivateRunId == ctx.RunId && checkout.RepositoryId == ctx.Pr.RepositoryId;

    private async Task CheckLocalAsync(ReviewContext ctx, string expected, CancellationToken ct)
    {
        if (ctx.RepoLease is not RepoCheckout checkout || !checkout.IsPrivate || checkout.IsDisposed
            || checkout.PrivateRunId != ctx.RunId || checkout.RepositoryId != ctx.Pr.RepositoryId
            || checkout.Path != ctx.RequireRepoDir())
            throw new InvalidOperationException("Resolve commits require this run's live private checkout.");
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before local head read");
        var actual = await git.GetHeadShaAsync(checkout.Path, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after local head read");
        if (checkout.IsDisposed || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Resolve local HEAD drifted from pinned or own committed progress.");
    }

    private async Task PersistPushFailureAsync(ReviewContext ctx, AppliedResolution[] applied, CancellationToken ct, bool rejected = false)
    {
        var resolve = ctx.RequireResolveState();
        var outcomes = new Dictionary<int, ResolutionOutcome>(resolve.ResolutionOutcomes);
        var details = new Dictionary<int, string>(resolve.ResolutionDetails);
        foreach (var item in applied)
        {
            outcomes[item.ThreadId] = ResolutionOutcome.PushFailed;
            details[item.ThreadId] = ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new { Status = "publish-failed" });
        }

        resolve.ResolutionOutcomes = outcomes;
        resolve.ResolutionDetails = details;
        resolve.AppliedResolutions = applied;
        await PersistActionsAsync(ctx, ct, rejected).ConfigureAwait(false);
    }

    private async Task PersistActionsAsync(ReviewContext ctx, CancellationToken ct, bool rejected = false)
    {
        var resolve = ctx.RequireResolveState();
        var verdicts = resolve.ThreadVerdicts.ToDictionary(v => v.ThreadId);
        var resolutions = resolve.AppliedResolutions.ToDictionary(r => r.ThreadId);
        var actions = resolve.ResolvableComments.Select(comment =>
        {
            var verdict = verdicts.GetValueOrDefault(comment.ThreadId)
                          ?? new ThreadVerdict(comment.ThreadId, TriageVerdict.OutOfScope, "no verdict", "low");
            var outcome = resolve.ResolutionOutcomes.GetValueOrDefault(comment.ThreadId, ResolutionOutcome.OutOfScope);
            var commit = resolutions.GetValueOrDefault(comment.ThreadId)?.CommitSha;
            if (outcome == ResolutionOutcome.Fixed && commit is null) outcome = ResolutionOutcome.OutOfScope;
            var created = resolve.ResolveActions.FirstOrDefault(a => a.RunId == ctx.RunId && a.ThreadId == comment.ThreadId)?.CreatedAt
                ?? _Clock.GetUtcNow();
            var action = new ResolveAction(0, ctx.RunId, comment.ThreadId, verdict.Verdict, outcome, commit, false, created);
            var body = ResolveReplyFormatter.Format(ctx, action);
            body += $"\n\n<!-- reviewforge-resolve:{ctx.RunId:N} -->";
            return action with { ReplyText = body };
        }).ToArray();
        logger?.LogDebug("resolve actions persisted: actionCount={ActionCount}", actions.Length);
        if (rejected)
            await store.SaveRejectedResolveActionsAsync(ctx.Pr, ctx.RunId, actions, ct).ConfigureAwait(false);
        else
            await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId, actions, ct).ConfigureAwait(false);
        resolve.ResolveActions = await store.GetResolveActionsAsync(ctx.Pr, actions.Select(a => a.ThreadId).ToArray(), ct).ConfigureAwait(false);
    }
}

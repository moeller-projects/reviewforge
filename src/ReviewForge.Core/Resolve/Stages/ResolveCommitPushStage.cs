using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Commits;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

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
        var priorActions = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        if (priorActions.Any(a => a.Outcome == ResolutionOutcome.PushUnconfirmed
                                  || (a.RunId == ctx.RunId && a.CommitSha is not null)))
            throw new InvalidOperationException("Resolve push has durable evidence from a prior attempt; reconcile it before retrying.");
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
                return;
            }
        }

        await PersistActionsAsync(ctx, ct).ConfigureAwait(false);
    }

    private async Task CommitAndPushAsync(ReviewContext ctx, AppliedResolution[] applied, PullRequest pr, string branch, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before resolve commit");
        var single = commitGranularity == ResolveCommitGranularity.Single;
        var groups = single
            ? [applied]
            : applied.GroupBy(r => string.Join("\0", r.Files.Order(RepoPath.PathComparer)), StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.ToArray()).ToArray();
        logger?.LogDebug("resolve commit groups: groupCount={GroupCount}, singleCommit={SingleCommit}", groups.Length, single);
        var pushStarted = false;
        try
        {
            foreach (var group in groups)
            {
                var representative = group[0];
                var verdict = resolve.ThreadVerdicts.FirstOrDefault(v => v.ThreadId == representative.ThreadId);
                var threadIds = group.Select(r => r.ThreadId).Order().ToArray();
                var message = ConventionalCommitBuilder.BuildResolve(
                    ctx.RunId, ctx.Pr.PrId, representative.ThreadId, verdict?.Category ?? "bug",
                    representative.Files[0], representative.Rationale, verdict?.Evidence ?? string.Empty, threadIds);
                var paths = single ? group.SelectMany(r => r.Files).Distinct(RepoPath.PathComparer).ToArray() : representative.Files;
                var sha = await git.CommitAsync(ctx.RequireRepoDir(), message, authorName, authorEmail, paths, ct).ConfigureAwait(false);
                var subject = ConventionalCommitBuilder.SubjectOf(message);
                logger?.LogDebug("resolve commit created: threadCount={ThreadCount}, fileCount={FileCount}",
                    threadIds.Length, paths.Count);
                for (var i = 0; i < applied.Length; i++)
                {
                    if (threadIds.Contains(applied[i].ThreadId))
                        applied[i] = applied[i] with {CommitSha = sha, CommitSubject = subject};
                }
            }

            var tip = await git.GetRemoteTipAsync(ctx.RequireRepoDir(), pr.CloneUrl, branch, pat, ct).ConfigureAwait(false);
            if (!string.Equals(tip, pr.SourceCommitSha, StringComparison.OrdinalIgnoreCase))
                throw new PrHeadChangedException(pr.SourceCommitSha, tip ?? "<missing>");
            // The claim can be lost during the commit loop and the asynchronous tip read
            // above; re-check it at the irreversible boundary itself, directly before push.
            logger?.LogDebug("resolve push boundary: groups={GroupCount}", groups.Length);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "at resolve push");
            resolve.AppliedResolutions = applied;
            // shortcut: mutable action rows only fence replay; use immutable intents before adding automatic recovery.
            await PersistActionsAsync(ctx, ct, ResolutionOutcome.PushUnconfirmed).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve push-intent persistence");
            pushStarted = true;
            await git.PushAsync(ctx.RequireRepoDir(), pr.CloneUrl, branch, pr.SourceCommitSha, pat, ct).ConfigureAwait(false);
        }
        catch (PrHeadChangedException)
        {
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", "pin"}});
            await PersistPushFailureAsync(ctx, applied).ConfigureAwait(false);
            throw;
        }
        catch
        {
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", pushStarted ? "unknown" : "rejected"}});
            if (!pushStarted)
                await PersistPushFailureAsync(ctx, applied).ConfigureAwait(false);
            // A sent push can have succeeded despite a transport/cancellation error. Never retry it blindly.
            throw;
        }

        logger?.LogDebug("resolve publish completed: pushedGroups={GroupCount}", groups.Length);
        ResolveTelemetry.ResolveCommitsPushed.Add(groups.Length);
        resolve.AppliedResolutions = applied;
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await PersistActionsAsync(ctx, audit.Token).ConfigureAwait(false);
    }

    private async Task PersistPushFailureAsync(ReviewContext ctx, AppliedResolution[] applied)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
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
        await PersistActionsAsync(ctx, audit.Token).ConfigureAwait(false);
    }

    private async Task PersistActionsAsync(ReviewContext ctx, CancellationToken ct, ResolutionOutcome? appliedOutcome = null)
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
            if (appliedOutcome is { } pending && commit is not null) outcome = pending;
            if (outcome == ResolutionOutcome.Fixed && commit is null) outcome = ResolutionOutcome.OutOfScope;
            return new ResolveAction(0, ctx.RunId, comment.ThreadId, verdict.Verdict, outcome, commit, false, _Clock.GetUtcNow());
        }).ToArray();
        logger?.LogDebug("resolve actions persisted: actionCount={ActionCount}", actions.Length);
        await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId, actions, ct).ConfigureAwait(false);
        resolve.ResolveActions = await store.GetResolveActionsAsync(ctx.Pr, actions.Select(a => a.ThreadId).ToArray(), ct).ConfigureAwait(false);
    }
}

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
    TimeProvider? clock = null,
    ITextTemplateRenderer? renderer = null) : IReviewStage
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private readonly ITextTemplateRenderer _Renderer = renderer ?? ScribanTextTemplateRenderer.Default;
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
                    details[item.ThreadId] = _Renderer.Render("Comments/resolve-detail", new { Status = "missing-branch" });
                resolve.ResolutionDetails = details;
                resolve.AppliedResolutions = [];
                logger?.LogDebug("resolve publish skipped: invalid source branch reference");
                logger?.LogWarning("resolve push unavailable: source ref is missing or not a branch for {Pr}", ctx.Pr);
            }
            else
            {
                await PersistActionsAsync(ctx, ct, applied.Select(item => item.ThreadId).ToHashSet())
                    .ConfigureAwait(false);
                await CommitAndPushAsync(ctx, applied, pr, refName["refs/heads/".Length..], ct).ConfigureAwait(false);
                return;
            }
        }

        await PersistActionsAsync(ctx, ct).ConfigureAwait(false);
    }

    private async Task CommitAndPushAsync(ReviewContext ctx, AppliedResolution[] applied, PullRequest pr, string branch, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        if (await store.GetResolvePushIntentAsync(ctx.Pr, ctx.RunId, ct).ConfigureAwait(false) is not null)
            throw new InvalidOperationException("Resolve push intent already exists; reconcile it instead of rerunning edits or push.");
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before resolve commit");
        var single = commitGranularity == ResolveCommitGranularity.Single;
        var groups = single
            ? [applied]
            : applied.GroupBy(r => string.Join("\0", r.Files.Order(RepoPath.PathComparer)), StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.ToArray()).ToArray();
        logger?.LogDebug("resolve commit groups: groupCount={GroupCount}, singleCommit={SingleCommit}", groups.Length, single);
        var intentPersisted = false;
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

            var intent = CreateIntent(ctx, pr, branch, applied);
            await store.SaveResolvePushIntentAsync(ctx.Pr, intent, ct).ConfigureAwait(false);
            intentPersisted = true;

            // Re-read the pinned head AFTER the durable intent write. PushAsync performs
            // its own compare-and-swap read at the remote ref update boundary.
            var tip = await git.GetRemoteTipAsync(ctx.RequireRepoDir(), pr.CloneUrl, branch, pat, ct).ConfigureAwait(false);
            if (!string.Equals(tip, pr.SourceCommitSha, StringComparison.OrdinalIgnoreCase))
                throw new PrHeadChangedException(pr.SourceCommitSha, tip ?? "<missing>");
            logger?.LogDebug("resolve push boundary: groups={GroupCount}", groups.Length);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "at resolve push");
            pushStarted = true;
            await git.PushAsync(ctx.RequireRepoDir(), pr.CloneUrl, branch, pr.SourceCommitSha, pat, ct).ConfigureAwait(false);

            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.ConfirmResolvePushIntentAsync(ctx.Pr, ctx.RunId, _Clock.GetUtcNow(), audit.Token)
                .ConfigureAwait(false);
        }
        catch (PrHeadChangedException)
        {
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", "pin"}});
            if (!intentPersisted) await PersistPushFailureAsync(ctx, applied).ConfigureAwait(false);
            else resolve.AppliedResolutions = applied;
            throw;
        }
        catch
        {
            ResolveTelemetry.ResolvePushFailures.Add(1, new TagList {{"reason", pushStarted ? "unknown" : "rejected"}});
            if (!intentPersisted) await PersistPushFailureAsync(ctx, applied).ConfigureAwait(false);
            else resolve.AppliedResolutions = applied;
            throw;
        }

        logger?.LogDebug("resolve publish completed: pushedGroups={GroupCount}", groups.Length);
        ResolveTelemetry.ResolveCommitsPushed.Add(groups.Length);
        resolve.AppliedResolutions = applied;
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

    private ResolvePushIntent CreateIntent(ReviewContext ctx, PullRequest pr, string branch, AppliedResolution[] applied)
    {
        var actions = BuildActions(ctx, applied);
        var appliedByThread = applied.ToDictionary(item => item.ThreadId);
        var pushActions = applied.Select(item =>
        {
            var action = actions.Single(a => a.ThreadId == item.ThreadId);
            var reply = CommentFormatter.WithBotPreamble(
                ReplyCommentsStage.FormatOutcome(ctx, action, appliedByThread, _Renderer), _Renderer);
            return new ResolvePushIntentAction(action.ThreadId, action.Verdict, action.Outcome,
                item.CommitSha!, item.CommitSubject ?? string.Empty, reply);
        }).ToArray();
        var summary = ReplyCommentsStage.FormatSummary(ctx, actions, applied, _Renderer);
        if (pushActions.Length > ResolvePushIntent.MaxActions
            || summary.Length + pushActions.Sum(action => action.ReplyText.Length) > ResolvePushIntent.MaxReplyPayloadChars)
            throw new InvalidOperationException($"Resolve push reply payload exceeds the {ResolvePushIntent.MaxReplyPayloadChars}-character durable limit.");

        return new ResolvePushIntent(ctx.RunId, pr.SourceCommitSha, branch,
            applied.Select(item => item.CommitSha!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            pushActions, summary, actions.All(action => action.Outcome != ResolutionOutcome.Deferred),
            _Clock.GetUtcNow(), null, new HashSet<int>(), false);
    }

    private ResolveAction[] BuildActions(ReviewContext ctx, IReadOnlyList<AppliedResolution> applied)
    {
        var resolve = ctx.RequireResolveState();
        var verdicts = resolve.ThreadVerdicts.ToDictionary(v => v.ThreadId);
        var resolutions = applied.ToDictionary(r => r.ThreadId);
        return resolve.ResolvableComments.Select(comment =>
        {
            var verdict = verdicts.GetValueOrDefault(comment.ThreadId)
                          ?? new ThreadVerdict(comment.ThreadId, TriageVerdict.OutOfScope, "no verdict", "low");
            var outcome = resolve.ResolutionOutcomes.GetValueOrDefault(comment.ThreadId, ResolutionOutcome.OutOfScope);
            var commit = resolutions.GetValueOrDefault(comment.ThreadId)?.CommitSha;
            if (outcome == ResolutionOutcome.Fixed && commit is null) outcome = ResolutionOutcome.OutOfScope;
            return new ResolveAction(0, ctx.RunId, comment.ThreadId, verdict.Verdict, outcome, commit, false, _Clock.GetUtcNow());
        }).ToArray();
    }

    private async Task PersistActionsAsync(ReviewContext ctx, CancellationToken ct, IReadOnlySet<int>? excludedThreads = null)
    {
        var resolve = ctx.RequireResolveState();
        var actions = BuildActions(ctx, resolve.AppliedResolutions)
            .Where(action => excludedThreads?.Contains(action.ThreadId) != true).ToArray();
        if (actions.Length == 0)
        {
            resolve.ResolveActions = [];
            return;
        }

        logger?.LogDebug("resolve actions persisted: actionCount={ActionCount}", actions.Length);
        await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId, actions, ct).ConfigureAwait(false);
        resolve.ResolveActions = await store.GetResolveActionsAsync(ctx.Pr, actions.Select(a => a.ThreadId).ToArray(), ct).ConfigureAwait(false);
    }
}

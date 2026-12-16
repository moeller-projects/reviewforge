using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Posts findings, then the acceptance-criteria summary and the PAT user's reviewer vote.
/// </summary>
public sealed class PublishFindingsStage(
    IPullRequestSource source,
    IFindingStore store,
    ILogger<PublishFindingsStage> logger,
    ReviewerVote? cleanVote = ReviewerVote.NoResponse,
    bool includeSuggestedFix = true,
    bool publishSummary = true) : IReviewStage
{
    /// <summary>Bounded concurrency for ADO writes; each finding is one HTTP round-trip.</summary>
    public const int MaxConcurrentPosts = 4;

    public string Name => "publish-findings";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        // Admit cancellation before any writes, then finish the bounded write set even
        // during shutdown. Claim guards remain live at every external write boundary.
        ct.ThrowIfCancellationRequested();
        ct = CancellationToken.None;

        // Fresh publication evidence must never advance the processed-comment snapshot.
        var publicationThreads = ctx.ComparisonThreads is not null
            ? await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false) : ctx.Fetch.Threads;
        var plan = FindingPublicationPlan.Create(ctx.Validation.AcceptedFindings, publicationThreads,
            ctx.Reasoning.Collector.RegressedKeys, ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, ctx.Fetch.CurrentUser!.Id);
        foreach (var finding in plan.ToPost.Concat(plan.Updates).Where(f => f.Comparison is not null))
            finding.PublicationMarker = FindingPublication.Marker(ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, finding);
        LogPlan(ctx, plan);

        PublishGuardChecks.ThrowIfClaimLost(ctx, "before publish");
        var executor = new FindingPublicationExecutor(source, store, logger, includeSuggestedFix);
        // Anchors belong to the fetched head, never a superseding force-push.
        await executor.EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
        var publishedFixCount = await executor.PublishAsync(ctx, plan, ct).ConfigureAwait(false);

        // Readers must see the findings and replies before the summary.
        var summaryThreadId = await PublishSummaryAsync(ctx, publishedFixCount, ct).ConfigureAwait(false);
        await CompleteReviewAsync(ctx, summaryThreadId, ct).ConfigureAwait(false);
    }

    private void LogPlan(ReviewContext ctx, FindingPublicationPlan plan)
    {
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug(
                "publish-findings: {ToPostCount} findings to post ({InlineCount} inline, {GeneralCount} general), {UpdateCount} finding updates, {LiveFixedCount} live-thread fixes, {RegressedCount} regressed threads",
                plan.ToPost.Count,
                plan.ToPost.Count(f => f is {Anchor: not null, AnchorDowngraded: false}),
                plan.ToPost.Count(f => f is not {Anchor: not null, AnchorDowngraded: false}),
                plan.Updates.Count, plan.LiveFixedReplies.Count, plan.RegressedThreadIds.Count);

        foreach (var suppressed in plan.SuppressedLegacyFindings)
            logger.LogInformation("suppressing finding {Key}: live bot thread already exists", suppressed.DedupeKey);
        foreach (var finding in ctx.Validation.AcceptedFindings)
        {
            if (finding.DedupeKey is { } key && plan.RegressedThreadIds.TryGetValue(key, out var threadId))
                logger.LogInformation("suppressing finding {Key}: regressed thread {ThreadId} is reopened by triage instead", key, threadId);
        }
    }

    private async Task<int?> PublishSummaryAsync(ReviewContext ctx, int publishedFixCount, CancellationToken ct)
    {
        if (!publishSummary) return null;
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before summary");
        return await source.PostGeneralCommentAsync(
                ctx.Pr,
                CommentFormatter.FormatSummary(
                    ctx.RequireResult(), ctx.Fetch.WorkItems, ctx.Triage.UnansweredThreads, ctx.Classification.Kind,
                    appliedFixCount: publishedFixCount,
                    duplicateCount: ctx.Validation.AcceptedFindings.Count(f => f.IsDuplicate)),
                dedupeKey: null,
                ct: ct)
            .ConfigureAwait(false);
    }

    private async Task CompleteReviewAsync(ReviewContext ctx, int? summaryThreadId, CancellationToken ct)
    {
        var acceptanceCriteria = ctx.RequireResult().Narrative.AcceptanceCriteria ?? [];
        var workItemsWithCriteria = ctx.Fetch.WorkItems
            .Where(item => !string.IsNullOrWhiteSpace(item.AcceptanceCriteria))
            .Select(item => item.Id)
            .ToHashSet();
        var criteriaReportedForEveryWorkItem = workItemsWithCriteria.All(id => acceptanceCriteria.Any(v => v.WorkItemId == id));
        var allAcceptanceCriteriaMet = criteriaReportedForEveryWorkItem
                                       && acceptanceCriteria.All(v => v.Status == AcStatus.Met);
        var hasActiveQuestions = ctx.Triage.UnansweredThreads.Count > 0
                                || ctx.RequireResult().Uncertainties.Count > 0;
        var needsAttention = ctx.Validation.AcceptedFindings.Count > 0
                            || !allAcceptanceCriteriaMet
                            || hasActiveQuestions;
        if (!needsAttention && summaryThreadId is { } postedSummaryId)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before closing clean review summary");
            await source.SetThreadStatusAsync(ctx.Pr, postedSummaryId, ReviewThreadStatus.Closed, ct)
                .ConfigureAwait(false);
        }

        if (needsAttention)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before vote");
            await source.SetReviewerVoteAsync(ctx.Pr, ctx.Fetch.CurrentUser!.Id, ReviewerVote.WaitingForAuthor, ct);
            logger.LogInformation("reviewer vote set to waiting-for-author for {User}", ctx.Fetch.CurrentUser!.DisplayName);
        }
        else if (cleanVote is { } vote)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before vote");
            await source.SetReviewerVoteAsync(ctx.Pr, ctx.Fetch.CurrentUser!.Id, vote, ct);
            logger.LogInformation("clean run: reviewer vote reset to {Vote} for {User}", vote, ctx.Fetch.CurrentUser!.DisplayName);
        }
    }
}

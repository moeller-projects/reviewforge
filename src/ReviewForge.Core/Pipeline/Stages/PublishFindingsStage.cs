using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 9: post findings (inline when the anchor holds, general otherwise), one summary
/// comment with acceptance-criteria verdicts, and set the PAT user's reviewer vote to
/// <see cref="ReviewerVote.WaitingForAuthor"/> when anything needs the author's attention,
/// or to the configured clean value on a fully clean run.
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
        // Cancelled-before-first-write: a shutdown requested during reasoning must not
        // leave a partial publish behind. From here to the end the stage finishes its
        // dedupe-safe write set even under shutdown cancellation — findings without their
        // summary, or a reply without its status, are worse than a slightly delayed
        // shutdown. The AlreadyReplied checks make a re-run safe,
        // but a clean run is cheaper than a recovered one. Claim guards stay live for
        // every write; the remaining work is bounded (one HTTP round-trip per write).
        ct.ThrowIfCancellationRequested();
        ct = CancellationToken.None;

        // Compared findings follow the semantic verdict; a key alone cannot prove coverage.
        // Refresh publication evidence without advancing the processed-comment snapshot.
        var publicationThreads = ctx.ComparisonThreads is not null
            ? await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false) : ctx.Fetch.Threads;
        var legacyKeys = ctx.Validation.AcceptedFindings.Where(f => f.Comparison is null)
            .Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
        var liveThreadKeys = publicationThreads
            .Where(t => t.DedupeKey is not null
                        && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
            .Select(t => t.DedupeKey!)
            .ToHashSet(StringComparer.Ordinal);

        var regressedThreadIds = publicationThreads
            .Where(t => t.DedupeKey is not null
                        && legacyKeys.Contains(t.DedupeKey)
                        && ctx.Reasoning.Collector.RegressedKeys.Contains(t.DedupeKey)
                        && t.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed)
            .ToDictionary(t => t.DedupeKey!, t => t.Id, StringComparer.Ordinal);

        var updates = ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate && f.Comparison is not null
                && f.DedupeKey is not null && !regressedThreadIds.ContainsKey(f.DedupeKey))
            .Where(f => FindingPublication.FindPosted(publicationThreads, ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, f, ctx.Fetch.CurrentUser!.Id) is not null
                || FindingPublication.FindUpdateTarget(publicationThreads, f, ctx.Fetch.CurrentUser!.Id) is not null)
            .ToList();
        var updateKeys = updates.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        var toPost = ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate)
            .Where(f => f.DedupeKey is null || (!updateKeys.Contains(f.DedupeKey)
                && !regressedThreadIds.ContainsKey(f.DedupeKey)
                && (f.Comparison is not null || !liveThreadKeys.Contains(f.DedupeKey))))
            .ToList();
        foreach (var finding in toPost.Concat(updates).Where(f => f.Comparison is not null))
            finding.PublicationMarker = FindingPublication.Marker(ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, finding);

        // Fixed findings with a live bot thread are NOT suppressed: the fix lands as a
        // reply on the existing thread (Mechanism B would otherwise swallow it).
        var liveFixedReplies = ctx.Validation.AcceptedFindings
            .Where(f => !f.IsDuplicate && f.Comparison is null && f.AppliedFix is not null
                        && f.DedupeKey is not null
                        && liveThreadKeys.Contains(f.DedupeKey)
                        && !regressedThreadIds.ContainsKey(f.DedupeKey))
            .Select(f => (Key: f.DedupeKey!,
                ThreadId: publicationThreads.First(t => t.DedupeKey == f.DedupeKey
                    && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending).Id,
                Body: FixCommentFormatter.FormatFixedFinding(f, f.AppliedFix!)))
            .ToList();
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug(
                "publish-findings: {ToPostCount} findings to post ({InlineCount} inline, {GeneralCount} general), {UpdateCount} finding updates, {LiveFixedCount} live-thread fixes, {RegressedCount} regressed threads",
                toPost.Count,
                toPost.Count(f => f is {Anchor: not null, AnchorDowngraded: false}),
                toPost.Count(f => f is not {Anchor: not null, AnchorDowngraded: false}),
                updates.Count, liveFixedReplies.Count, regressedThreadIds.Count);

        foreach (var suppressed in ctx.Validation.AcceptedFindings.Where(f => f.Comparison is null && f.DedupeKey is not null && liveThreadKeys.Contains(f.DedupeKey)))
        {
            logger.LogInformation("suppressing finding {Key}: live bot thread already exists", suppressed.DedupeKey);
        }

        foreach (var finding in ctx.Validation.AcceptedFindings)
        {
            if (finding.DedupeKey is { } key && regressedThreadIds.TryGetValue(key, out var threadId))
            {
                logger.LogInformation("suppressing finding {Key}: regressed thread {ThreadId} is reopened by triage instead", key, threadId);
            }
        }

        PublishGuardChecks.ThrowIfClaimLost(ctx, "before publish");

        // Head-SHA TOCTOU guard: the checkout, diff, and anchors were computed against the
        // stage-1 head. A force-push mid-run must not receive comments for superseded code.
        await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);

        var publishedFixCount = 0;
        var posted = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        // Keep successful mappings observable even if a later post or reply fails.
        var newlyPosted = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        ctx.Published = ctx.Published with {PostedThreadIds = posted, NewlyPostedThreadIds = newlyPosted};

        foreach (var finding in ctx.Validation.AcceptedFindings.Where(f =>
                     !f.IsDuplicate && f.Comparison is null && f.DedupeKey is not null && liveThreadKeys.Contains(f.DedupeKey)))
        {
            var thread = publicationThreads.First(t => t.DedupeKey == finding.DedupeKey
                && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending);
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, thread.Id, audit.Token).ConfigureAwait(false);
            posted[finding.DedupeKey!] = thread.Id;
        }

        if (regressedThreadIds.Count > 0)
        {
            // Fetch is the pre-triage snapshot. A planned reopen is not a successful
            // publication: reconcile only when the external thread is actually live.
            var currentThreads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            foreach (var (key, threadId) in regressedThreadIds)
            {
                if (currentThreads.Any(t => t.Id == threadId && t.DedupeKey == key
                    && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending))
                {
                    using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await store.MarkFindingPublishedAsync(ctx.RunId, key, threadId, audit.Token).ConfigureAwait(false);
                    posted[key] = threadId;
                }
            }
        }

        using var gate = new SemaphoreSlim(MaxConcurrentPosts, MaxConcurrentPosts);

        var inlineTasks = toPost
            .Where(f => f is {Anchor: not null, AnchorDowngraded: false})
            .Select(async finding =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "during publish");
                    // A fixed finding is anchored at the FIX range: ADO applies a suggestion
                    // block to the thread's anchored range.
                    var toPublish = finding.AppliedFix is { } fix
                        ? finding with
                        {
                            Anchor = new FindingAnchor(
                                fix.Proposal.FilePath, fix.Proposal.StartLine, fix.Proposal.EndLine)
                        }
                        : finding;
                    if (!includeSuggestedFix)
                        toPublish = toPublish with { Suggestion = null };
                    var threadId = await source.PostFindingThreadAsync(ctx.Pr, toPublish, ct).ConfigureAwait(false);
                    newlyPosted[finding.DedupeKey!] = threadId;
                    posted[finding.DedupeKey!] = threadId;
                    // Confirmed publication bookkeeping must survive execution cancellation.
                    using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, threadId, audit.Token).ConfigureAwait(false);
                    FindingsTelemetry.FindingsPosted.Add(1, new TagList {{"kind", "inline"}});
                    if (finding.AppliedFix is { } applied)
                    {
                        Interlocked.Increment(ref publishedFixCount);
                        AutoFixTelemetry.FixesApplied.Add(
                            1, FixTags(applied.Proposal.Origin, finding.RuleId));
                    }

                }
                finally
                {
                    gate.Release();
                }
            });

        var generalTasks = toPost
            .Where(f => f is not {Anchor: not null, AnchorDowngraded: false})
            .Select(async finding =>
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "during publish");
                    var body = CommentFormatter.FormatFinding(finding, includeSuggestedFix);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "before general finding");
                    var threadId = await source.PostGeneralCommentAsync(ctx.Pr, body, finding.DedupeKey, ct)
                        .ConfigureAwait(false);
                    newlyPosted[finding.DedupeKey!] = threadId;
                    posted[finding.DedupeKey!] = threadId;
                    using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, threadId, audit.Token).ConfigureAwait(false);
                    FindingsTelemetry.FindingsPosted.Add(1, new TagList {{"kind", "general"}});
                }
                finally
                {
                    gate.Release();
                }
            });

        await Task.WhenAll(inlineTasks.Concat(generalTasks)).ConfigureAwait(false);
        logger.LogDebug(
            "publish-findings: finding posts completed with {PostedCount} posted thread ids and {PublishedFixCount} fixes",
            posted.Count, publishedFixCount);

        // Re-check before sequential replies to close the TOCTOU window after finding posts.
        await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);

        foreach (var finding in updates)
        {
            var key = finding.DedupeKey!;
            var currentThreads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            var thread = FindingPublication.FindPosted(currentThreads, ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, finding, ctx.Fetch.CurrentUser!.Id);
            if (thread is null)
            {
                thread = FindingPublication.FindUpdateTarget(currentThreads, finding, ctx.Fetch.CurrentUser!.Id)
                    ?? throw new InvalidOperationException("Finding update target is no longer an owned open thread.");
                await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before finding update");
                await source.ReplyToThreadAsync(ctx.Pr, thread.Id, FindingPublication.FormatUpdate(finding, includeSuggestedFix), ct).ConfigureAwait(false);
                ReviewTelemetry.ThreadsReplied.Add(1);
                if (finding.AppliedFix is { } applied)
                {
                    publishedFixCount++;
                    AutoFixTelemetry.FixesApplied.Add(1, FixTags(applied.Proposal.Origin, finding.RuleId));
                }
            }
            posted[key] = thread.Id;
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.MarkFindingPublishedAsync(ctx.RunId, key, thread.Id, audit.Token).ConfigureAwait(false);
        }

        // Live-thread fixed findings reply with the suggestion body instead of opening a
        // duplicate finding thread.
        foreach (var (key, threadId, body) in liveFixedReplies)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix reply on thread {threadId}");
            if (await AlreadyRepliedAsync(ctx, threadId, body, ct).ConfigureAwait(false))
            {
                logger.LogInformation("thread {ThreadId}: fix reply already posted by a previous attempt — skipping", threadId);
                continue;
            }

            PublishGuardChecks.ThrowIfClaimLost(ctx, $"at fix reply on thread {threadId}");
            await source.ReplyToThreadAsync(ctx.Pr, threadId, body, ct).ConfigureAwait(false);
            ReviewTelemetry.ThreadsReplied.Add(1);
            AutoFixTelemetry.FixesApplied.Add(1, FixTags(FixOrigin.Deterministic, "existing-thread"));
            Interlocked.Increment(ref publishedFixCount);
        }

        ctx.Published = ctx.Published with {PostedThreadIds = posted};

        // Summary must post AFTER findings (readers of the PR see findings first).
        int? summaryThreadId = null;
        if (publishSummary)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before summary");
            summaryThreadId = await source.PostGeneralCommentAsync(
                    ctx.Pr,
                    CommentFormatter.FormatSummary(
                        ctx.RequireResult(), ctx.Fetch.WorkItems, ctx.Triage.UnansweredThreads, ctx.Classification.Kind,
                        appliedFixCount: publishedFixCount,
                        duplicateCount: ctx.Validation.AcceptedFindings.Count(f => f.IsDuplicate)),
                    dedupeKey: null,
                    ct: ct)
                .ConfigureAwait(false);
        }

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

    private static TagList FixTags(FixOrigin origin, string rule)
        => new() {{"origin", origin.ToString().ToLowerInvariant()}, {"rule", rule}};

    private async Task EnsureHeadUnchangedAsync(ReviewContext ctx, CancellationToken ct)
    {
        var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
        var reviewed = ctx.RequirePullRequest().SourceCommitSha;
        if (!string.Equals(current.SourceCommitSha, reviewed, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("PR head changed during run ({Reviewed} → {Current}); aborting before publication",
                reviewed, current.SourceCommitSha);
            throw new PrHeadChangedException(reviewed, current.SourceCommitSha);
        }
    }


    /// <summary>
    /// Re-fetch the thread immediately before replying: a previous attempt or a
    /// competing run may have posted this exact reply after ctx.Fetch.Threads was fetched.
    /// </summary>
    private async Task<bool> AlreadyRepliedAsync(ReviewContext ctx, int threadId, string text, CancellationToken ct)
    {
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        return threads.FirstOrDefault(t => t.Id == threadId)?.LastNonSystemComment is {IsBot: true} last
               && string.Equals(last.Text.Trim(), text.Trim(), StringComparison.Ordinal);
    }
}

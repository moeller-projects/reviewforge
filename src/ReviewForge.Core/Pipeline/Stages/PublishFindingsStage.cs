using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Comments;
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
    AutoFixOptions? autoFix = null,
    bool includeSuggestedFix = true) : IReviewStage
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
        // shutdown. The AlreadyReplied/SuggestionAlreadyPosted checks make a re-run safe,
        // but a clean run is cheaper than a recovered one. Claim guards stay live for
        // every write; the remaining work is bounded (one HTTP round-trip per write).
        ct.ThrowIfCancellationRequested();
        ct = CancellationToken.None;
        var publishSuggestedFix = ctx.FixContinuation?.Selection.SourceReview?.IncludeSuggestedFix ?? includeSuggestedFix;
        var durable = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false);
        async Task RecordRootAsync(string key, int threadId)
        {
            if (durable?.Findings.Any(f => f.DedupeKey == key) == true)
                await store.RecordFindingPublicationAsync(ctx.RunId, key, threadId, newlyPosted: true, ct).ConfigureAwait(false);
            else
                await store.MarkFindingPublishedAsync(ctx.RunId, key, threadId, ct).ConfigureAwait(false);
        }

        var pushedFixRowIds = new Dictionary<string, int>(StringComparer.Ordinal);

        // CommitOnHead reconciliation FIRST: pushed-fix rows from PRIOR runs (crash orphans —
        // the push landed but its replies never did) get their "Fixed in {sha}" replies now,
        // constructed entirely from the durable record. Rows of THIS run flow through the
        // normal paths below and are marked replied as each reply lands.
        if (autoFix is {IsCommitOnHead: true})
        {
            // Reconciliation is a publish write path too: validate the run's reviewed head
            // (or its own pushed head) before any orphan reply is attempted.
            await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
            foreach (var fix in await store.GetUnrepliedPushedFixesAsync(ctx.Pr, ct).ConfigureAwait(false))
            {
                if (fix.RunId == ctx.RunId)
                {
                    pushedFixRowIds[fix.DedupeKey] = fix.Id;
                    continue;
                }

                await new PushedFixPublisher(source, store, logger).ReconcileAsync(ctx, fix, ct).ConfigureAwait(false);
            }
        }

        // Compared findings follow the semantic verdict; a key alone cannot prove coverage.
        // Refresh publication evidence without advancing the processed-comment snapshot.
        var publicationThreads = ctx.ComparisonThreads is not null
            ? await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false) : ctx.Fetch.Threads;
        var legacyKeys = ctx.Validation.AcceptedFindings.Where(f => f.Comparison is null)
            .Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
        var liveThreadKeys = publicationThreads
            .Where(t => ctx.FixContinuation is null || (t.Comments.Count > 0 && t.Comments[0].IsBot
                && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id))
            .Where(t => t.DedupeKey is not null
                        && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
            .Select(t => t.DedupeKey!)
            .ToHashSet(StringComparer.Ordinal);

        var regressedThreadIds = publicationThreads
            .Where(t => ctx.FixContinuation is null || (t.Comments.Count > 0 && t.Comments[0].IsBot
                && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id))
            .Where(t => t.DedupeKey is not null
                        && legacyKeys.Contains(t.DedupeKey)
                        && ctx.Reasoning.Collector.RegressedKeys.Contains(t.DedupeKey)
                        && t.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed)
            .ToDictionary(t => t.DedupeKey!, t => t.Id, StringComparer.Ordinal);

        var updates = ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate)
            .Where(f => SourceIntent(ctx, f) is { } intent ? intent.ExistingThreadId is not null
                : f.Comparison is not null && f.DedupeKey is not null && !regressedThreadIds.ContainsKey(f.DedupeKey)
                    && (FindSourcePosted(ctx, publicationThreads, f) is not null
                        || FindingPublication.FindUpdateTarget(publicationThreads, f, ctx.Fetch.CurrentUser!.Id) is not null))
            .ToList();
        var updateKeys = updates.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        var toPost = ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate)
            .Where(f => SourceIntent(ctx, f) is { } intent ? intent.ExistingThreadId is null
                : f.DedupeKey is null || (!updateKeys.Contains(f.DedupeKey)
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
                ThreadId: publicationThreads.First(t => t.DedupeKey == f.DedupeKey).Id,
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
                && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending
                && (ctx.FixContinuation is null || (t.Comments.Count > 0 && t.Comments[0].IsBot
                    && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id)));
            await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, thread.Id, ct).ConfigureAwait(false);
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
                    await store.MarkFindingPublishedAsync(ctx.RunId, key, threadId, ct).ConfigureAwait(false);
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
                    if (!publishSuggestedFix)
                        toPublish = toPublish with { Suggestion = null };
                    if (SourceIntent(ctx, finding) is { } intent)
                        toPublish = toPublish with { RenderedPublicationBody = intent.NewBody,
                            Anchor = intent.NewAnchor is { } frozenAnchor ? new(frozenAnchor.FilePath, frozenAnchor.StartLine, frozenAnchor.EndLine) : null };
                    var reconciled = await ReconcileSourceFindingAsync(ctx, finding,
                        toPublish.RenderedPublicationBody ?? CommentFormatter.FormatFinding(toPublish), ct).ConfigureAwait(false);
                    if (ctx.FixContinuation is not null)
                    {
                        if (reconciled is null) await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
                        PublishGuardChecks.ThrowIfClaimLost(ctx, "before source finding write");
                    }
                    var threadId = reconciled ?? await source.PostFindingThreadAsync(ctx.Pr, toPublish, ct).ConfigureAwait(false);
                    newlyPosted[finding.DedupeKey!] = threadId;
                    posted[finding.DedupeKey!] = threadId;
                    // Persist receipt and root attribution before any follow-up write.
                    await RecordRootAsync(finding.DedupeKey!, threadId).ConfigureAwait(false);
                    FindingsTelemetry.FindingsPosted.Add(1, new TagList {{"kind", "inline"}});
                    if (finding.AppliedFix is { } applied)
                    {
                        Interlocked.Increment(ref publishedFixCount);
                        AutoFixTelemetry.FixesApplied.Add(
                            1, FixTags(applied.Proposal.Origin, finding.RuleId));
                    }

                    if (finding.AppliedFix?.CommitSha is not null
                        && pushedFixRowIds.TryGetValue(finding.DedupeKey!, out var inlineRowId))
                    {
                        // The commit announcement WAS the finding body — the row is replied.
                        await store.MarkPushedFixRepliedAsync(inlineRowId, ct).ConfigureAwait(false);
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
                    var body = SourceIntent(ctx, finding)?.NewBody ?? CommentFormatter.FormatFinding(finding, publishSuggestedFix);
                    var reconciled = await ReconcileSourceFindingAsync(ctx, finding, body, ct).ConfigureAwait(false);
                    var committedRowId = finding.AppliedFix?.CommitSha is not null
                                         && finding.DedupeKey is { } key
                                         && pushedFixRowIds.TryGetValue(key, out var rowId)
                        ? rowId
                        : (int?) null;
                    if (committedRowId is { } existingRowId
                        && await FindPostedGeneralAsync(ctx, finding.DedupeKey!, body, ct).ConfigureAwait(false) is { } existingThreadId)
                    {
                        posted[finding.DedupeKey!] = existingThreadId;
                        await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, existingThreadId, ct).ConfigureAwait(false);
                        await store.MarkPushedFixRepliedAsync(existingRowId, ct).ConfigureAwait(false);
                        return;
                    }

                    if (ctx.FixContinuation is not null && reconciled is null)
                        await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "before general finding");
                    var threadId = reconciled ?? await source.PostGeneralCommentAsync(ctx.Pr, body, finding.DedupeKey, ct)
                        .ConfigureAwait(false);
                    newlyPosted[finding.DedupeKey!] = threadId;
                    posted[finding.DedupeKey!] = threadId;
                    await RecordRootAsync(finding.DedupeKey!, threadId).ConfigureAwait(false);
                    FindingsTelemetry.FindingsPosted.Add(1, new TagList {{"kind", "general"}});
                    if (committedRowId is { } postedRowId)
                    {
                        await store.MarkPushedFixRepliedAsync(postedRowId, ct).ConfigureAwait(false);
                    }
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

        // Re-check immediately before the sequential auto-fix writes. The initial check
        // protects the ordinary finding posts; this one closes the TOCTOU window before
        // live replies, commanded suggestions, and queued command replies.
        await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);

        foreach (var finding in updates)
        {
            var key = finding.DedupeKey!;
            var currentThreads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            var intent = SourceIntent(ctx, finding);
            var thread = FindSourcePosted(ctx, currentThreads, finding);
            if (thread is null)
            {
                thread = FindSourceUpdateTarget(ctx, currentThreads, finding)
                    ?? throw new InvalidOperationException("Finding update target is no longer the frozen owned thread.");
                await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before finding update");
                var updateBody = intent?.UpdateBody ?? FindingPublication.FormatUpdate(finding, publishSuggestedFix);
                var reconciled = await ReconcileSourceFindingAsync(ctx, finding, updateBody, ct, thread.Id).ConfigureAwait(false);
                if (ctx.FixContinuation is not null)
                {
                    if (reconciled is null) await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "before source finding update");
                }
                if (reconciled is null)
                    await source.ReplyToThreadAsync(ctx.Pr, thread.Id, updateBody, ct).ConfigureAwait(false);
                ReviewTelemetry.ThreadsReplied.Add(1);
                if (finding.AppliedFix is { } applied)
                {
                    publishedFixCount++;
                    AutoFixTelemetry.FixesApplied.Add(1, FixTags(applied.Proposal.Origin, finding.RuleId));
                }
            }
            posted[key] = thread.Id;
            await store.MarkFindingPublishedAsync(ctx.RunId, key, thread.Id, ct).ConfigureAwait(false);
            if (pushedFixRowIds.TryGetValue(key, out var updatedRowId))
                await store.MarkPushedFixRepliedAsync(updatedRowId, ct).ConfigureAwait(false);
        }

        // Live-thread fixed findings: reply with the fix body (never suppressed, never
        // re-posted as a new thread). Committed fixes (CommitOnHead) mark their pushed-fix
        // row replied — including the already-posted skip path (exactly-once convergence).
        foreach (var (key, threadId, body) in liveFixedReplies)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix reply on thread {threadId}");
            if (await AlreadyRepliedAsync(ctx, threadId, body, ct).ConfigureAwait(false))
            {
                logger.LogInformation("thread {ThreadId}: fix reply already posted by a previous attempt — skipping", threadId);
                if (pushedFixRowIds.TryGetValue(key, out var skippedRowId))
                {
                    await store.MarkPushedFixRepliedAsync(skippedRowId, ct).ConfigureAwait(false);
                }

                continue;
            }

            await source.ReplyToThreadAsync(ctx.Pr, threadId, body, ct).ConfigureAwait(false);
            ReviewTelemetry.ThreadsReplied.Add(1);
            AutoFixTelemetry.FixesApplied.Add(1, FixTags(FixOrigin.Deterministic, "existing-thread"));
            Interlocked.Increment(ref publishedFixCount);
            if (pushedFixRowIds.TryGetValue(key, out var rowId))
            {
                await store.MarkPushedFixRepliedAsync(rowId, ct).ConfigureAwait(false);
            }
        }

        // Commanded fixes: a new suggestion thread WITHOUT a dedupe property (invisible
        // to triage and publish suppression), plus a link reply on the command thread.
        // CommitOnHead: committed commanded fixes skip this entirely — stage 10 queued a
        // "Fixed in {sha}" reply instead of a suggestion.
        foreach (var fix in ctx.AutoFix.AppliedFixes.Where(f => f.Proposal.SourceThreadId is not null && f.CommitSha is null))
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before fix suggestion");
            var commandThreadId = fix.Proposal.SourceThreadId!.Value;
            var anchor = new ThreadAnchor(
                fix.Proposal.FilePath, fix.Proposal.StartLine, fix.Proposal.EndLine);
            var excerpt = ctx.AutoFix.FixCommands.FirstOrDefault(c => c.ThreadId == commandThreadId)?.QuotedComment
                          ?? string.Empty;
            var body = FixCommentFormatter.FormatFixedFinding(fix.Proposal, excerpt);
            if (await SuggestionAlreadyPostedAsync(ctx, anchor, body, ct).ConfigureAwait(false))
            {
                logger.LogInformation(
                    "command thread {ThreadId}: matching suggestion already posted — skipping",
                    commandThreadId);
                continue;
            }

            await source.PostSuggestionThreadAsync(ctx.Pr, anchor, body, ct)
                .ConfigureAwait(false);
            await PersistCommandAuditAsync(ctx, ct).ConfigureAwait(false);
            Interlocked.Increment(ref publishedFixCount);
            AutoFixTelemetry.FixesApplied.Add(1, FixTags(FixOrigin.LlmCommanded, "thread-command"));
            // This guard deliberately sits after the awaited suggestion write and directly
            // before the link reply, so a lost claim cannot add a second command-thread write.
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix command link on thread {commandThreadId}");
            var link = ScribanTextTemplateRenderer.Default.Render("Comments/fix-suggestion-link", new
            {
                Path = fix.Proposal.FilePath,
                fix.Proposal.StartLine,
                fix.Proposal.EndLine,
            });
            await source.ReplyToThreadAsync(ctx.Pr, commandThreadId, CommentFormatter.WithBotPreamble(link), ct)
                .ConfigureAwait(false);
            ReviewTelemetry.ThreadsReplied.Add(1);
        }

        // Replies the auto-fix stage queued (declines, verifier failures, exhausted budget)
        // and, in CommitOnHead mode, stage 10's "Fixed in {sha}" replies. A reply that has a
        // pushed-fix row ("thread-{id}" key) marks it replied — including the already-posted
        // skip path (exactly-once convergence).
        if (ctx.FixContinuation?.Selection.SourceReview is { } frozenSource)
        {
            var writes = frozenSource.Writes.Where(w => w.Id.StartsWith("command-", StringComparison.Ordinal)).ToArray();
            if (writes.Length != frozenSource.CommandReplies.Length)
                throw new InvalidOperationException("Frozen command replies lack source delivery intents.");
            var delivery = new SourceReviewDelivery(source, store);
            foreach (var write in writes)
                await delivery.ApplyAsync(ctx, write.Id, superseded: false, ct).ConfigureAwait(false);
        }
        foreach (var (threadId, text) in ctx.FixContinuation is null ? ctx.AutoFix.FixCommandReplies : [])
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix command reply on thread {threadId}");
            var body = CommentFormatter.WithBotPreamble(text);
            var markedRowId = pushedFixRowIds.TryGetValue($"{AppliedFix.CommandKeyPrefix}{threadId}", out var commandRowId)
                ? commandRowId
                : (int?) null;
            if (await AlreadyRepliedAsync(ctx, threadId, body, ct).ConfigureAwait(false))
            {
                logger.LogInformation("thread {ThreadId}: fix reply already posted by a previous attempt — skipping", threadId);
                if (markedRowId is { } skippedRowId)
                {
                    await store.MarkPushedFixRepliedAsync(skippedRowId, ct).ConfigureAwait(false);
                }

                continue;
            }

            await source.ReplyToThreadAsync(ctx.Pr, threadId, body, ct).ConfigureAwait(false);
            ReviewTelemetry.ThreadsReplied.Add(1);
            if (markedRowId is { } rowId)
            {
                await store.MarkPushedFixRepliedAsync(rowId, ct).ConfigureAwait(false);
            }
        }

        ctx.Published = ctx.Published with {PostedThreadIds = posted};

        // Summary must post AFTER findings (readers of the PR see findings first).
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before summary");
        var summaryBody = ctx.FixContinuation?.Selection.SourceReview?.SummaryBody ?? CommentFormatter.FormatSummary(
            ctx.RequireResult(), ctx.Fetch.WorkItems, ctx.Triage.UnansweredThreads, ctx.Classification.Kind,
            appliedFixCount: publishedFixCount,
            duplicateCount: ctx.Validation.AcceptedFindings.Count(f => f.IsDuplicate));
        var summaryThreadId = await PublishSourceSummaryAsync(ctx, summaryBody, ct).ConfigureAwait(false);

        var acceptanceCriteria = ctx.RequireResult().Narrative.AcceptanceCriteria ?? [];
        var workItemsWithCriteria = ctx.FixContinuation?.Selection.SourceReview?.RequiredCriteriaIds.ToHashSet()
            ?? ctx.Fetch.WorkItems.Where(item => !string.IsNullOrWhiteSpace(item.AcceptanceCriteria))
                .Select(item => item.Id).ToHashSet();
        var criteriaReportedForEveryWorkItem = workItemsWithCriteria.All(id => acceptanceCriteria.Any(v => v.WorkItemId == id));
        var allAcceptanceCriteriaMet = criteriaReportedForEveryWorkItem
                                       && acceptanceCriteria.All(v => v.Status == AcStatus.Met);
        var hasActiveQuestions = ctx.Triage.UnansweredThreads.Count > 0
                                || ctx.RequireResult().Uncertainties.Count > 0;
        var needsAttention = ctx.Validation.AcceptedFindings.Count > 0
                            || !allAcceptanceCriteriaMet
                            || hasActiveQuestions;
        if (!needsAttention)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before closing clean review summary");
            await source.SetThreadStatusAsync(ctx.Pr, summaryThreadId, ReviewThreadStatus.Closed, ct)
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

    private Task PersistCommandAuditAsync(ReviewContext ctx, CancellationToken ct)
    {
        var findings = AppliedFixPersistence.BuildFinalRows(
            ctx, key => ctx.Published.PostedThreadIds.TryGetValue(key, out var id) ? id : null);
        var pr = ctx.RequirePullRequest();
        return store.SaveRunAsync(
            new ReviewRun(
                ctx.RunId, ctx.Pr, pr.SourceCommitSha, ctx.Classification.Kind,
                ctx.StartedAt, CompletedAt: null, Success: false, findings),
            ct);
    }

    private async Task EnsureHeadUnchangedAsync(ReviewContext ctx, CancellationToken ct)
    {
        var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
        // CommitOnHead: the run's own push (stage 10) is the one legal head movement —
        // publish happens against the pushed head. Any movement BEYOND it still fails the run.
        var reviewed = ctx.AutoFix.PushedHeadSha ?? ctx.RequirePullRequest().SourceCommitSha;
        if (!string.Equals(current.SourceCommitSha, reviewed, StringComparison.OrdinalIgnoreCase))
        {
            logger.LogWarning("PR head changed during run ({Reviewed} → {Current}); aborting before publication",
                reviewed, current.SourceCommitSha);
            throw new PrHeadChangedException(reviewed, current.SourceCommitSha);
        }
    }

    private async Task<bool> SuggestionAlreadyPostedAsync(
        ReviewContext ctx, ThreadAnchor anchor, string body, CancellationToken ct)
    {
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        return threads.Any(thread =>
            thread.Anchor is { } existingAnchor
            && existingAnchor == anchor
            && thread.Comments.FirstOrDefault(comment => comment.Origin != ThreadCommentOrigin.System) is {IsBot: true} first
            && string.Equals(first.Text.Trim(), body.Trim(), StringComparison.Ordinal));
    }

    private async Task<int?> FindPostedGeneralAsync(
        ReviewContext ctx, string dedupeKey, string text, CancellationToken ct)
    {
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        return threads.FirstOrDefault(t =>
            t.DedupeKey == dedupeKey
            && t.LastNonSystemComment is {IsBot: true} last
            && string.Equals(last.Text.Trim(), text.Trim(), StringComparison.Ordinal))?.Id;
    }


    /// <summary>
    /// Re-fetch the thread immediately before replying: a previous attempt or a
    /// competing run may have posted this exact reply after ctx.Fetch.Threads was fetched.
    /// </summary>
    private static FixSourceTargetIntent? SourceIntent(ReviewContext ctx, RichFinding finding)
        => finding.DedupeKey is { } key
            ? ctx.FixContinuation?.Selection.SourceReview?.FindingTargets.GetValueOrDefault(key)
                ?? ctx.FixContinuation?.Selection.Items.FirstOrDefault(item => item.Key == key)?.SourceTarget : null;

    private static ReviewThread? FindSourceUpdateTarget(ReviewContext ctx, IReadOnlyList<ReviewThread> threads, RichFinding finding)
        => SourceIntent(ctx, finding) is { } intent
            ? threads.SingleOrDefault(t => intent.ExistingThreadId is not null
                && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending
                && intent.Matches(t, finding.DedupeKey!, ctx.Fetch.CurrentUser!))
            : FindingPublication.FindUpdateTarget(threads, finding, ctx.Fetch.CurrentUser!.Id);

    private static ReviewThread? FindSourcePosted(ReviewContext ctx, IReadOnlyList<ReviewThread> threads, RichFinding finding)
    {
        if (SourceIntent(ctx, finding) is not { } intent)
            return FindingPublication.FindPosted(threads, ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, finding, ctx.Fetch.CurrentUser!.Id);
        return threads.SingleOrDefault(t => intent.Matches(t, finding.DedupeKey!, ctx.Fetch.CurrentUser!)
            && (intent.ExistingThreadId is null ? t.Comments[0].Text == intent.NewBody
                : t.Id == intent.ExistingThreadId && t.Comments.Any(c => c.IsBot
                    && c.AuthorId == ctx.Fetch.CurrentUser!.Id && c.Text == intent.UpdateBody)));
    }

    private async Task<int?> ReconcileSourceFindingAsync(ReviewContext ctx, RichFinding finding, string body,
        CancellationToken ct, int? updateTarget = null)
    {
        if (ctx.FixContinuation is null) return null;
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var intent = SourceIntent(ctx, finding);
        if (intent is not null && intent.ExistingThreadId != updateTarget)
            throw new InvalidOperationException("Finding publication cannot change its frozen root/update operation.");
        var anchor = intent?.NewAnchor ?? (finding is { Anchor: not null, AnchorDowngraded: false }
            ? new ThreadAnchor(finding.Anchor.FilePath, finding.Anchor.StartLine, finding.Anchor.EndLine) : null);
        var evidence = threads.SingleOrDefault(t => (updateTarget is null ? t.DedupeKey == finding.DedupeKey : t.Id == updateTarget)
            && (updateTarget is not null && intent is not null ? intent.Matches(t, finding.DedupeKey!, ctx.Fetch.CurrentUser!) : t.Anchor == anchor)
            && (updateTarget is null
                ? t.Comments.Count > 0 && t.Comments[0].IsBot && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id && t.Comments[0].Text == body
                : t.Comments.Any(c => c.IsBot && c.AuthorId == ctx.Fetch.CurrentUser!.Id && c.Text == body)));
        if (evidence is not null)
        {
            await store.MarkFindingPublishedAsync(ctx.RunId, finding.DedupeKey!, evidence.Id, ct).ConfigureAwait(false);
            return evidence.Id;
        }
        if (updateTarget is not null && FindSourceUpdateTarget(ctx, threads, finding)?.Id != updateTarget)
            throw new InvalidOperationException("Finding update target changed before publication intent.");
        var run = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source publication shell.");
        var row = run.Findings.Single(f => f.DedupeKey == finding.DedupeKey);
        if (row.PublicationAttempted || row.Published)
            throw new InvalidOperationException("Source finding attempt is unobserved; no blind repost is allowed.");
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before source finding intent");
        await store.SetFindingPublicationAttemptedAsync(ctx.RunId, finding.DedupeKey!, true, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after source finding intent");
        if (updateTarget is not null)
        {
            var currentThreads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after final source finding target read");
            if (FindSourceUpdateTarget(ctx, currentThreads, finding)?.Id != updateTarget)
                throw new InvalidOperationException("Finding update target changed after publication intent.");
        }
        return null;
    }

    private async Task<int> PublishSourceSummaryAsync(ReviewContext ctx, string body, CancellationToken ct)
    {
        if (ctx.FixContinuation is null)
            return await source.PostGeneralCommentAsync(ctx.Pr, body, null, ct).ConfigureAwait(false);
        var checkpoints = (IFixContinuationStore)store;
        var checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
        var progress = checkpoint.Progress[0];
        if (progress.SourceSummaryThreadId is { } known) return known;
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var evidence = threads.SingleOrDefault(t => t.Anchor is null && t.Comments.Count > 0
            && t.Comments[0].IsBot && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id && t.Comments[0].Text == body);
        int id;
        if (evidence is not null) id = evidence.Id;
        else
        {
            if (progress.SourceSummaryAttempted)
                throw new InvalidOperationException("Source summary attempt is unobserved; reconciliation pending.");
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, checkpoint.Selection.Items[0].Key,
                progress with { SourceSummaryAttempted = true }, ct).ConfigureAwait(false);
            progress = checkpoint.Progress[0];
            await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before source summary write");
            id = await source.PostGeneralCommentAsync(ctx.Pr, body, null, ct).ConfigureAwait(false);
        }
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before source summary confirmation");
        await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, checkpoint.Selection.Items[0].Key,
            progress with { SourceSummaryAttempted = true, SourceSummaryThreadId = id }, ct).ConfigureAwait(false);
        return id;
    }

    private async Task<bool> AlreadyRepliedAsync(ReviewContext ctx, int threadId, string text, CancellationToken ct)
    {
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        return threads.FirstOrDefault(t => t.Id == threadId)?.LastNonSystemComment is {IsBot: true} last
               && string.Equals(last.Text.Trim(), text.Trim(), StringComparison.Ordinal);
    }
}

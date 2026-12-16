using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Pipeline;

/// <summary>Executes finding writes and keeps confirmed identities observable before fallible audit writes.</summary>
internal sealed class FindingPublicationExecutor(
    IPullRequestSource source,
    IFindingStore store,
    ILogger<PublishFindingsStage> logger,
    bool includeSuggestedFix)
{
    public async Task<int> PublishAsync(ReviewContext ctx, FindingPublicationPlan plan, CancellationToken ct)
    {
        var posted = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var newlyPosted = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        ctx.Published = ctx.Published with {PostedThreadIds = posted, NewlyPostedThreadIds = newlyPosted};

        await ReconcileAsync(ctx, plan, posted, ct).ConfigureAwait(false);
        var publishedFixCount = await PostAsync(ctx, plan.ToPost, posted, newlyPosted, ct).ConfigureAwait(false);
        logger.LogDebug(
            "publish-findings: finding posts completed with {PostedCount} posted thread ids and {PublishedFixCount} fixes",
            posted.Count, publishedFixCount);

        // Re-check before sequential replies to close the TOCTOU window after finding posts.
        await EnsureHeadUnchangedAsync(ctx, ct).ConfigureAwait(false);
        publishedFixCount += await ReplyAsync(ctx, plan, posted, ct).ConfigureAwait(false);
        ctx.Published = ctx.Published with {PostedThreadIds = posted};
        return publishedFixCount;
    }

    private async Task ReconcileAsync(ReviewContext ctx, FindingPublicationPlan plan,
        ConcurrentDictionary<string, int> posted, CancellationToken ct)
    {
        foreach (var (key, threadId) in plan.LegacyLiveThreads)
        {
            await AuditAsync(ctx, key, threadId).ConfigureAwait(false);
            posted[key] = threadId;
        }

        if (plan.RegressedThreadIds.Count == 0) return;
        // A planned reopen is not a successful publication: reconcile only actually live threads.
        var currentThreads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        foreach (var (key, threadId) in plan.RegressedThreadIds)
        {
            if (currentThreads.Any(t => t.Id == threadId && t.DedupeKey == key
                && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending))
            {
                await AuditAsync(ctx, key, threadId).ConfigureAwait(false);
                posted[key] = threadId;
            }
        }
    }

    private async Task<int> PostAsync(ReviewContext ctx, IReadOnlyList<RichFinding> findings,
        ConcurrentDictionary<string, int> posted, ConcurrentDictionary<string, int> newlyPosted, CancellationToken ct)
    {
        var publishedFixCount = 0;
        using var gate = new SemaphoreSlim(PublishFindingsStage.MaxConcurrentPosts, PublishFindingsStage.MaxConcurrentPosts);
        // Preserve inline-first admission while sharing the cap with general findings.
        var ordered = findings.Where(f => f is {Anchor: not null, AnchorDowngraded: false})
            .Concat(findings.Where(f => f is not {Anchor: not null, AnchorDowngraded: false}));
        await Task.WhenAll(ordered.Select(async finding =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "during publish");
                var inline = finding is {Anchor: not null, AnchorDowngraded: false};
                int threadId;
                if (inline)
                {
                    // ADO applies suggestion blocks to the thread's anchored FIX range.
                    var toPublish = finding.AppliedFix is { } fix
                        ? finding with { Anchor = new FindingAnchor(fix.Proposal.FilePath, fix.Proposal.StartLine, fix.Proposal.EndLine) }
                        : finding;
                    if (!includeSuggestedFix)
                        toPublish = toPublish with { Suggestion = null };
                    threadId = await source.PostFindingThreadAsync(ctx.Pr, toPublish, ct).ConfigureAwait(false);
                }
                else
                {
                    var body = CommentFormatter.FormatFinding(finding, includeSuggestedFix);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "before general finding");
                    threadId = await source.PostGeneralCommentAsync(ctx.Pr, body, finding.DedupeKey, ct).ConfigureAwait(false);
                }
                newlyPosted[finding.DedupeKey!] = threadId;
                posted[finding.DedupeKey!] = threadId;
                await AuditAsync(ctx, finding.DedupeKey!, threadId).ConfigureAwait(false);
                FindingsTelemetry.FindingsPosted.Add(1, new TagList {{"kind", inline ? "inline" : "general"}});
                if (inline && finding.AppliedFix is { } applied)
                {
                    Interlocked.Increment(ref publishedFixCount);
                    AutoFixTelemetry.FixesApplied.Add(1, FixTags(applied.Proposal.Origin, finding.RuleId));
                }
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
        return publishedFixCount;
    }

    private async Task<int> ReplyAsync(ReviewContext ctx, FindingPublicationPlan plan,
        ConcurrentDictionary<string, int> posted, CancellationToken ct)
    {
        var publishedFixCount = 0;
        foreach (var finding in plan.Updates)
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
            await AuditAsync(ctx, key, thread.Id).ConfigureAwait(false);
        }

        foreach (var (key, threadId, body) in plan.LiveFixedReplies)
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
            publishedFixCount++;
        }
        return publishedFixCount;
    }

    private async Task AuditAsync(ReviewContext ctx, string key, int threadId)
    {
        // Confirmed publication bookkeeping must survive execution cancellation.
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.MarkFindingPublishedAsync(ctx.RunId, key, threadId, audit.Token).ConfigureAwait(false);
    }

    public async Task EnsureHeadUnchangedAsync(ReviewContext ctx, CancellationToken ct)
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

    private async Task<bool> AlreadyRepliedAsync(ReviewContext ctx, int threadId, string text, CancellationToken ct)
    {
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        return threads.FirstOrDefault(t => t.Id == threadId)?.LastNonSystemComment is {IsBot: true} last
               && string.Equals(last.Text.Trim(), text.Trim(), StringComparison.Ordinal);
    }

    private static TagList FixTags(FixOrigin origin, string rule)
        => new() {{"origin", origin.ToString().ToLowerInvariant()}, {"rule", rule}};
}

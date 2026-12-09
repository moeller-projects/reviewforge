using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 8: plan and apply thread triage — answer/resolve/reopen per agent decision,
/// auto-resolve findings that no longer reproduce, flag unanswered threads for humans.
/// Guarded by the publish claim before any external write.
/// </summary>
/// <remarks>Cancellation is checked once at stage entry (before the first external write)
/// so a shutdown requested during reasoning can never produce a partially published PR.
/// After that check the stage runs to completion on a non-cancelled token: per-thread
/// "reply then status" is the unit that must never tear mid-shutdown, the claim guard is
/// re-checked before every write, and the remaining work is bounded. The publish stages
/// apply the same policy.</remarks>
public sealed class TriageThreadsStage(IPullRequestSource source, ILogger<TriageThreadsStage> logger, IFindingStore? store = null) : IReviewStage
{
    public string Name => "triage-threads";


    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        // Cancelled-before-first-write: a shutdown requested during reasoning must not
        // leave a partial publish behind. From here to the end the stage finishes its
        // dedupe-safe write set even under shutdown cancellation — per-thread "reply then
        // status" is the unit that must never tear, and the AlreadyReplied checks make a
        // re-run safe but a clean run cheaper than a recovered one. Claim guards stay live
        // for every write; the remaining work is bounded (one HTTP round-trip per op).
        ct.ThrowIfCancellationRequested();
        ct = CancellationToken.None;
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before triage");

        var botThreads = ctx.Fetch.Threads.Where(t => t.DedupeKey is not null).ToList();
        var agentActions = ctx.RequireResult().Narrative.ThreadActions ?? [];
        logger.LogDebug(
            "triage-threads: evaluating {BotThreadCount} bot threads and {AgentActionCount} agent actions",
            botThreads.Count, agentActions.Length);

        // Only findings validated in this run count as current. Prior keys remain in
        // persistence for deduplication, but must not keep stale bot threads alive.
        var currentKeys = ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        currentKeys.UnionWith(ctx.Reasoning.Collector.RedetectedKeys);

        var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
        var reviewed = ctx.Fetch.PullRequest!.SourceCommitSha;
        if (!string.Equals(current.SourceCommitSha, reviewed, StringComparison.OrdinalIgnoreCase))
        {
            throw new PrHeadChangedException(reviewed, current.SourceCommitSha);
        }

        if (!ctx.ResumeFixContinuation) ctx.Triage = ComputePlan(ctx);
        var opCount = ctx.Triage.Plan.Count(o => o.Op != TriageOp.None);
        logger.LogInformation("triage plan: {BotThreads} bot threads, {Actions} agent actions, {Ops} ops, {Unanswered} unanswered", botThreads.Count, agentActions.Length, opCount, ctx.Triage.UnansweredThreads.Count);
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug(
                "triage-threads: plan has {ReplyCount} replies, {StatusCount} status changes, {NoOpCount} no-op operations and {CurrentKeyCount} current finding keys",
                ctx.Triage.Plan.Count(o => !string.IsNullOrWhiteSpace(o.Comment)),
                ctx.Triage.Plan.Count(o => o.NewStatus is not null),
                ctx.Triage.Plan.Count(o => o.Op == TriageOp.None),
                currentKeys.Count);

        if (ctx.FixContinuation?.Selection.SourceReview is { } frozen)
        {
            var delivery = new SourceReviewDelivery(source, store ?? throw new InvalidOperationException("Missing source delivery store."));
            // Source progress shares a revision fence; serialize these writes, not unrelated legacy triage.
            if (frozen.ThreadOperations.Count(op => op.Op != TriageOp.None) != frozen.Writes.Count(w => w.Id.StartsWith("triage-", StringComparison.Ordinal)))
                throw new InvalidOperationException("Frozen triage lacks source delivery intents.");
            foreach (var write in frozen.Writes.Where(w => w.Id.StartsWith("triage-", StringComparison.Ordinal)))
                await delivery.ApplyAsync(ctx, write.Id, superseded: false, ct).ConfigureAwait(false);
            return;
        }

        // Threads are independent; only reply-then-status per thread must stay sequential.
        using var gate = new SemaphoreSlim(4, 4);
        var tasks = ctx.Triage.Plan
            .Where(op => op.Op != TriageOp.None)
            .Select(op => ApplyAsync(ctx, op, gate, ct));
        await Task.WhenAll(tasks).ConfigureAwait(false);

        foreach (var threadId in ctx.Triage.UnansweredThreads)
        {
            logger.LogWarning("thread {ThreadId} has a pending human reply the agent did not answer", threadId);
        }
    }

    /// <summary>Pure planning also freezes the source summary before continuation publication starts.</summary>
    public static TriageOutcome ComputePlan(ReviewContext ctx)
    {
        var botThreads = ctx.Fetch.Threads.Where(t => t.DedupeKey is not null).ToList();
        var agentActions = ctx.RequireResult().Narrative.ThreadActions ?? [];
        var currentKeys = ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        currentKeys.UnionWith(ctx.Reasoning.Collector.RedetectedKeys);
        var plan = ThreadTriage.Plan(botThreads, currentKeys, agentActions, CommentFormatter.WithBotPreamble,
            ctx.Reasoning.Collector.RegressedKeys.ToHashSet(StringComparer.Ordinal), ctx.RequirePullRequest().SourceCommitSha);
        var duplicates = ctx.Validation.AcceptedFindings.Where(f => f.IsDuplicate).ToArray();
        var protectedThreads = duplicates.SelectMany(f => f.Comparison!.ThreadIds).ToHashSet();
        var duplicateKeys = duplicates.Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
        var suppressedRegressions = botThreads.Where(t => duplicateKeys.Contains(t.DedupeKey)
            && t.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed).Select(t => t.Id).ToHashSet();
        // Keep the covering discussion open; do not surface a second report by reopening another thread.
        plan = plan.Where(op =>
            (!protectedThreads.Contains(op.ThreadId) || op.NewStatus is not (ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed))
            && (!suppressedRegressions.Contains(op.ThreadId) || op.Op != TriageOp.Reopen)).ToArray();
        var effectiveActions = agentActions.Where(a => plan.Any(op => op.ThreadId == a.ThreadId && op.Op != TriageOp.None)).ToArray();
        return new() { Plan = plan, UnansweredThreads = ThreadTriage.Unanswered(botThreads, effectiveActions) };
    }

    private async Task ApplyAsync(ReviewContext ctx, TriageOperation op, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before write on thread {op.ThreadId}");

            if (!string.IsNullOrWhiteSpace(op.Comment))
            {
                var text = CommentFormatter.WithBotPreamble(op.Comment);
                if (await AlreadyRepliedAsync(ctx, op.ThreadId, text, ct).ConfigureAwait(false))
                {
                    logger.LogInformation("thread {ThreadId}: reply already posted by a previous attempt — skipping", op.ThreadId);
                }
                else
                {
                    await source.ReplyToThreadAsync(ctx.Pr, op.ThreadId, text, ct).ConfigureAwait(false);
                    ReviewTelemetry.ThreadsReplied.Add(1);
                }
            }

            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before status write on thread {op.ThreadId}");

            if (op.NewStatus is { } status)
            {
                await source.SetThreadStatusAsync(ctx.Pr, op.ThreadId, status, ct).ConfigureAwait(false);
                if (status == ReviewThreadStatus.Fixed)
                {
                    ReviewTelemetry.ThreadsResolved.Add(1);
                }
            }

            logger.LogInformation("thread {ThreadId}: {Op}", op.ThreadId, op.Op);
        }
        finally
        {
            gate.Release();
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
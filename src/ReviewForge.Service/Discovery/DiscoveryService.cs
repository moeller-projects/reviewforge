using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>Coordinates recovery, bounded new-work discovery, reporting and retention.</summary>
public sealed class DiscoveryService(
    IPullRequestSource source,
    IFindingStore store,
    DiscoveryCandidateEvaluator evaluator,
    DiscoveryRunScheduler scheduler,
    DiscoveryWarmup warmup,
    DiscoveryOptions options,
    RetentionOptions retention,
    ILogger<DiscoveryService>? logger = null,
    TimeProvider? clock = null,
    ResolvePushRecoveryService? resolvePushRecovery = null)
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private DateTimeOffset _LastPrune = DateTimeOffset.MinValue;
    private CompletedDiscoverySweep? _LatestCompletedSweep;

    public CompletedDiscoverySweep? LatestCompletedSweep => Volatile.Read(ref _LatestCompletedSweep);

    public async Task<DiscoveryReport> RunSweepAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var activity = ReviewForgeTelemetry.Source.StartActivity("discovery.sweep");
        var started = Stopwatch.GetTimestamp();
        // Recovery must not depend on inventory, creator filters or eligibility for new work.
        IReadOnlyList<ResolvePushPrRecovery> recoveries = resolvePushRecovery is null ? []
            : await resolvePushRecovery.RecoverPendingAsync(options.MaxDegreeOfParallelism, ct).ConfigureAwait(false);
        var candidates = await source.GetOpenPullRequestsAsync(ct);
        DiscoveryTelemetry.DiscoveryCandidates.Add(candidates.Count);
        var enqueued = new ConcurrentQueue<PrKey>();
        var skipped = new ConcurrentQueue<SkippedPr>();
        var interesting = 0;
        var scheduling = scheduler.BeginSweep();
        var warmups = warmup.BeginSweep();

        void Skip(PrKey pr, string reason)
        {
            skipped.Enqueue(new(pr, reason));
            DiscoveryTelemetry.DiscoverySkipped.Add(1, new TagList { { ReviewForgeTelemetry.TagReason, NormalizeReason(reason) } });
        }

        await Parallel.ForEachAsync(candidates, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Max(1, options.MaxDegreeOfParallelism), CancellationToken = ct,
        }, async (candidate, token) =>
        {
            try
            {
                var assessment = await evaluator.EvaluateAsync(candidate, token).ConfigureAwait(false);
                if (assessment.Plan is not { } plan)
                {
                    Skip(candidate.Key, assessment.Reason);
                    return;
                }
                Interlocked.Increment(ref interesting);
                var scheduled = await scheduling.ScheduleAsync(plan, token).ConfigureAwait(false);
                if (scheduled.Request is null)
                {
                    Skip(candidate.Key, scheduled.Reason);
                    return;
                }
                enqueued.Enqueue(candidate.Key);
                warmups.Schedule(candidate, token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiscoveryTelemetry.DiscoveryCandidateErrors.Add(1);
                logger?.LogWarning(ex, "discovery candidate {Pr} faulted; isolated as a skip", candidate.Key);
                Skip(candidate.Key, $"error: {ex.GetType().Name}");
            }
        }).ConfigureAwait(false);

        var report = new DiscoveryReport(candidates.Count, interesting,
            [.. enqueued.OrderBy(k => k.Org, StringComparer.Ordinal).ThenBy(k => k.Project, StringComparer.Ordinal)
                .ThenBy(k => k.RepositoryId, StringComparer.Ordinal).ThenBy(k => k.PrId)],
            [.. skipped.OrderBy(s => s.Pr.Org, StringComparer.Ordinal).ThenBy(s => s.Pr.Project, StringComparer.Ordinal)
                .ThenBy(s => s.Pr.RepositoryId, StringComparer.Ordinal).ThenBy(s => s.Pr.PrId)])
        {
            ResolvePushRecoveries = [.. recoveries.OrderBy(r => r.Pr.Org, StringComparer.Ordinal)
                .ThenBy(r => r.Pr.Project, StringComparer.Ordinal).ThenBy(r => r.Pr.RepositoryId, StringComparer.Ordinal)
                .ThenBy(r => r.Pr.PrId)],
        };
        LogReport(report);
        // Warmups belong to sweep duration and must finish before the completed snapshot is published.
        await warmups.CompleteAsync().ConfigureAwait(false);
        DiscoveryTelemetry.DiscoverySweepDurationMilliseconds.Record(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        await PruneIfDueAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _LatestCompletedSweep, new CompletedDiscoverySweep(_Clock.GetUtcNow(), report));
        return report;
    }

    private void LogReport(DiscoveryReport report)
    {
        logger?.LogInformation("discovery sweep: {Candidates} candidates, {Interesting} interesting, {Enqueued} enqueued, {Skipped} skipped",
            report.Candidates, report.Interesting, report.Enqueued.Count, report.Skipped.Count);
        foreach (var recovery in report.ResolvePushRecoveries)
            logger?.LogInformation(
                "Resolve push recovery {Pr}: {Status}, {Confirmed} confirmed intents, {Posted} replies, {Observed} existing replies, {Unresolved} unresolved, error {Error}",
                recovery.Pr, recovery.Status, recovery.Outcome.ConfirmedIntents, recovery.Outcome.PostedReplies,
                recovery.Outcome.ObservedReplies, recovery.Outcome.Unresolved, recovery.Error);
        foreach (var skip in report.Skipped) logger?.LogDebug("discovery skipped {Pr}: {Reason}", skip.Pr, skip.Reason);
    }

    private async Task PruneIfDueAsync(CancellationToken ct)
    {
        var now = _Clock.GetUtcNow();
        if (now - _LastPrune < TimeSpan.FromHours(1)) return;
        _LastPrune = now;
        var pruned = await store.PruneAsync(now.AddDays(-retention.Days), retention.MinRunsPerPr, ct);
        if (pruned > 0)
            logger?.LogInformation("retention pruned {Pruned} runs older than {RetentionDays} days (kept last {MinRunsPerPr} runs per PR)",
                pruned, retention.Days, retention.MinRunsPerPr);
    }

    /// <summary>Maps a skip reason to a bounded, low-cardinality label for metrics.</summary>
    internal static string NormalizeReason(string reason)
    {
        if (reason == "draft") return "draft";
        if (reason.StartsWith("target branch", StringComparison.Ordinal)) return "target-branch-not-watched";
        if (reason == "no linked work items") return "no-linked-work-items";
        if (reason == "head already reviewed") return "head-already-reviewed";
        if (reason.StartsWith("head failing; backoff", StringComparison.Ordinal)) return "head-failing-backoff";
        if (reason == "enqueue cap reached") return "enqueue-cap-reached";
        if (reason == "review already in flight") return "already-in-flight";
        if (reason == "queue full") return "queue-full";
        var sb = new StringBuilder(reason.Length);
        foreach (var ch in reason) sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-');
        return sb.ToString().Trim('-');
    }
}

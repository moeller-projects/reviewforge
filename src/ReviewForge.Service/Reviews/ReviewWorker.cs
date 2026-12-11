using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>
/// Configured consumers drain the bounded ingest queue concurrently. A failed run is logged,
/// marked Failed, and persisted; a failed review does not stop the remaining consumers.
/// </summary>
public sealed class ReviewWorker(
    IReviewQueue queue,
    IOptions<HostOptions> hostOptions,
    RunTracker tracker,
    IPipelineBuilder pipelineBuilder,
    InFlightClaims claims,
    IFindingStore store,
    ILogger<ReviewWorker> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var group = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        ExceptionDispatchInfo? failure = null;
        async Task ConsumeAsync()
        {
            try { await ProcessQueueAsync(group.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (group.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(ex), null);
                await group.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
        var workers = new Task[hostOptions.Value.WorkerCount];
        // Schedule independently; a fault cancels siblings so WhenAll can surface it
        // after their bounded cleanup instead of silently losing consumer capacity.
        for (var i = 0; i < workers.Length; i++)
            workers[i] = Task.Run(ConsumeAsync, group.Token);
        try { await Task.WhenAll(workers).ConfigureAwait(false); }
        catch { failure?.Throw(); throw; }
    }

    private async Task ProcessQueueAsync(CancellationToken stoppingToken)
    {
        await foreach (var delivery in queue.ReadAllAsync(stoppingToken))
        {
            var request = delivery.Request;
            var lease = delivery.Lease;
            using var runScope = logger.BeginScope(new Dictionary<string, object>
            {
                ["RunId"] = request.RunId,
                ["Repo"] = request.Pr.RepositoryId,
                ["PrId"] = request.Pr.PrId,
                ["Pr"] = request.Pr.ToString(),
            });

            var repoTag = new TagList {{ReviewForgeTelemetry.TagRepoId, request.Pr.RepositoryId}, {"kind", request.Kind.ToString().ToLowerInvariant()}};
            var runStart = Stopwatch.GetTimestamp();
            ReviewContext? ctx = null;
            var ownsClaim = false;
            using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var heartbeatStop = new CancellationTokenSource();
            QueueLeaseHeartbeat? heartbeat = null;
            Task? heartbeatTask = null;
            async Task<bool> AcknowledgeAsync()
            {
                heartbeatStop.Cancel();
                if (heartbeatTask is not null) await heartbeatTask.ConfigureAwait(false);
                return heartbeat is { IsValid: true } && queue.Acknowledge(heartbeat.CurrentLease);
            }
            try
            {
                var activeHeartbeat = new QueueLeaseHeartbeat(
                    currentLease => queue.RenewClaim(currentLease), lease, executionCancellation, _Clock);
                heartbeat = activeHeartbeat;
                heartbeatTask = activeHeartbeat.RunUntilCancelled(heartbeatStop.Token);
                // A crash after execution finalization but before queue ack must not run the
                // same execution again. Finalized is independent of diagnostic capture,
                // expiry, emptiness and completeness. The durable queue lease is renewed
                // during this read; PR ownership is transferred only for unfinished work.
                if (store is IRunExecutionStore executions &&
                    await executions.IsExecutionFinalizedAsync(request.RunId, executionCancellation.Token))
                {
                    var terminal = await store.GetRunAsync(request.RunId, executionCancellation.Token);
                    if (terminal?.CompletedAt is null)
                        throw new InvalidOperationException("Finalized execution has no terminal run.");
                    tracker.Set(request.RunId, request.Pr, terminal.Success ? RunState.Completed : RunState.Failed,
                        kind: request.Kind);
                    if (await AcknowledgeAsync())
                        logger.LogInformation("run {RunId} already finalized; acknowledging reclaimed request", request.RunId);
                    else
                    {
                        logger.LogInformation("run {RunId} was finalized but its queue lease was lost before acknowledgement", request.RunId);
                    }
                    continue;
                }

                if (!activeHeartbeat.IsValid)
                {
                    logger.LogWarning("queue lease was lost during preflight for run {RunId}; leaving request for reclamation", request.RunId);
                    continue;
                }
                if (!claims.TryClaimOrTransfer(request.Pr, request.RunId, request.RunId, lease.Token, out var holder))
                {
                    if (holder == request.RunId)
                    {
                        logger.LogInformation("leaving duplicate attempt {RunId} unacknowledged while its owner finishes", request.RunId);
                    }
                    else
                    {
                        logger.LogInformation("skipping run {RunId} for {Pr}: claim held by {Holder}", request.RunId, request.Pr, holder);
                        if (await AcknowledgeAsync())
                            tracker.Set(request.RunId, request.Pr, RunState.Skipped, "claim lost while queued", request.Kind);
                    }
                    continue;
                }

                ownsClaim = true;
                tracker.Register(request);
                ctx = new ReviewContext(request.Pr, _Clock.GetUtcNow(), request.RunId)
                {
                    RunKind = request.Kind,
                    PublishGuard = () => claims.IsHeldBy(request.Pr, request.RunId, lease.Token) && activeHeartbeat.IsValid,
                    EnqueueContext = request.EnqueueContext,
                    Trigger = request.Trigger,
                    ForceReview = request.ForceReview,
                };

                tracker.Set(request.RunId, request.Pr, RunState.Running, kind: request.Kind);
                logger.LogInformation("review run {RunId} started for {Pr}", request.RunId, request.Pr);
                ReviewTelemetry.ReviewsStarted.Add(1, repoTag);

                await pipelineBuilder.Build(request.Kind, request, ctx,
                    new TrackedRunProgress(tracker, request.RunId)).RunAsync(ctx, executionCancellation.Token);
                activeHeartbeat.ThrowIfLost();

                if (!ctx.Terminated)
                {
                    await FinalizeExecutionAsync(ctx, TimeSpan.FromSeconds(5));
                    if (!activeHeartbeat.IsValid)
                        logger.LogWarning("run {RunId} finalized but lost its queue lease; preserving the committed outcome for recovery", request.RunId);
                }
                else activeHeartbeat.ThrowIfLost();
                var state = ctx.Terminated ? RunState.Skipped : RunState.Completed;
                tracker.Set(request.RunId, request.Pr, state, ctx.TerminationReason, request.Kind);
                logger.LogInformation("run {RunId} {State}: {Reason}",
                    request.RunId, state, ctx.TerminationReason ?? "ok");
                var tags = repoTag;
                tags.Add(ReviewForgeTelemetry.TagResult, ctx.Terminated ? "skipped" : "completed");
                ReviewTelemetry.ReviewsCompleted.Add(1, tags);
                ReviewTelemetry.ReviewDurationMilliseconds.Record(
                    Stopwatch.GetElapsedTime(runStart).TotalMilliseconds, tags);
            }
            catch (Exception ex) when (ctx is null)
            {
                tracker.Register(request);
                // Preflight is not execution: never replace an existing terminal result or
                // acknowledge a request whose durable status could not be established.
                logger.LogError(ex, "preflight failed for run {RunId}; durable records preserved and request left for reclamation", request.RunId);
                throw;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && heartbeat?.IsValid != false)
            {
                // Host shutdown mid-run: leave a truthful failure record. Best-effort with a
                // hard timeout — never the (cancelled) stoppingToken — and if the store is
                // already torn down the startup ShellReaperService finalizes the orphaned
                // shell on next boot. The tracker must reach the same terminal state as the
                // persisted row: a leftover Running entry would read as alive until the
                // tracker's own eviction.
                tracker.Set(request.RunId, request.Pr, RunState.Failed, "cancelled by host shutdown", request.Kind);
                await PersistFailureAsync(request, ctx, TimeSpan.FromSeconds(5));
                return;
            }
            catch (PrHeadChangedException ex)
            {
                // A force-push mid-run is a normal race, not an operational failure: no
                // error page, no wrong-iteration writes. The sweep reviews the new head.
                logger.LogInformation(
                    "run {RunId} for {Pr} superseded mid-run (head moved from {Old} to {New})",
                    request.RunId, request.Pr, ex.Expected, ex.Actual);
                tracker.Set(request.RunId, request.Pr, RunState.Failed, ex.Message, request.Kind);
                await PersistFailureAsync(request, ctx, TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                var failure = ex;
                if (heartbeat is { IsValid: false })
                {
                    try { heartbeat.ThrowIfLost(); }
                    catch (Exception leaseFailure) { failure = leaseFailure; }
                }
                if (ctx?.Terminated == true && heartbeat is { IsValid: false })
                {
                    logger.LogWarning(failure, "run {RunId} lost its queue lease after a gate skip; leaving the request for reclamation", request.RunId);
                    tracker.Remove(request.RunId);
                }
                else
                {
                    logger.LogError(failure, "run {RunId} for {Pr} failed", request.RunId, request.Pr);
                    tracker.Set(request.RunId, request.Pr, RunState.Failed, "internal error — see run log", request.Kind);
                    var tags = repoTag;
                    tags.Add(ReviewForgeTelemetry.TagResult, "failed");
                    ReviewTelemetry.ReviewsCompleted.Add(1, tags);
                    ReviewTelemetry.ReviewDurationMilliseconds.Record(
                        Stopwatch.GetElapsedTime(runStart).TotalMilliseconds, tags);
                    await PersistFailureAsync(request, ctx, TimeSpan.FromSeconds(5));
                }
            }
            finally
            {
                // Only executions we actually started are acked here. Successful preflight
                // of a finalized request acknowledges explicitly; failed preflight remains reclaimable.
                heartbeatStop.Cancel();
                try
                {
                    if (heartbeatTask is not null) await heartbeatTask.ConfigureAwait(false);
                }
                finally
                {
                    try
                    {
                        if (ctx is not null && !await AcknowledgeAsync())
                        {
                            logger.LogInformation("run {RunId} finished without owning its queue lease; request left for reclamation", request.RunId);
                        }
                    }
                    finally
                    {
                        try { ctx?.Dispose(); }
                        finally
                        {
                            if (ownsClaim) claims.Release(request.Pr, request.RunId, lease.Token);
                            else claims.Release(request.Pr, request.RunId);
                        }
                    }
                }
            }
        }
    }

    private async Task FinalizeExecutionAsync(ReviewContext ctx, TimeSpan timeout)
    {
        using var token = new CancellationTokenSource(timeout);
        // The independent durable completion marker is the execution lifecycle signal.
        if (store is not IRunExecutionStore executions)
            throw new InvalidOperationException("The finding store must support execution completion.");
        await executions.FinalizeExecutionAsync(ctx.RunId, _Clock.GetUtcNow(), token.Token);
    }

    /// <summary>
    /// Best-effort failure record so discovery backoff has memory. Never throws.
    /// Uses a hard timeout — never the possibly-cancelled run token.
    /// </summary>
    private async Task PersistFailureAsync(ReviewRequest request, ReviewContext? ctx, TimeSpan timeout)
    {
        // A journal/notification failure after a gate skip must not turn the skip into a stored run.
        if (ctx?.Terminated == true) return;
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            // Finalization may have committed before its caller observed a fault or lease loss.
            if (store is IRunExecutionStore finalized && await finalized.IsExecutionFinalizedAsync(request.RunId, timeoutCts.Token))
            {
                var terminal = await store.GetRunAsync(request.RunId, timeoutCts.Token);
                if (terminal?.CompletedAt is null)
                    throw new InvalidOperationException("Finalized execution has no terminal run.");
                tracker.Set(request.RunId, request.Pr, terminal.Success ? RunState.Completed : RunState.Failed, kind: request.Kind);
                logger.LogWarning("run {RunId} already finalized; preserving its committed outcome after a late failure", request.RunId);
                return;
            }
            await store.SaveRunAsync(new ReviewRun(
                request.RunId,
                request.Pr,
                ctx?.Fetch.PullRequest?.SourceCommitSha ?? request.HeadSha ?? string.Empty,
                ctx?.Classification.Kind ?? ReviewKind.Full,
                ctx?.StartedAt ?? request.EnqueuedAt,
                _Clock.GetUtcNow(),
                Success: false,
                Findings: [],
                Pipeline: request.Kind.ToString(),
                FindingObservations: ctx?.SnapshotFindingObservations(),
                Diagnostics: ctx?.SnapshotDiagnostics()), timeoutCts.Token);
            if (ctx is not null) await FinalizeExecutionAsync(ctx, timeout);
        }
        catch (Exception storeEx)
        {
            logger.LogWarning(storeEx, "failed to persist failure record for run {RunId}", request.RunId);
        }
    }
}
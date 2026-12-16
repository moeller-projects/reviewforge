using System.Diagnostics;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>Owns one delivery from durable preflight through exact-owner cleanup. Never shared between consumers.</summary>
internal sealed class ReviewAttempt(
    ReviewRequest request,
    QueueLease lease,
    IReviewQueue queue,
    RunTracker tracker,
    IPipelineBuilder pipelineBuilder,
    InFlightClaims claims,
    IFindingStore store,
    ILogger<ReviewWorker> logger,
    TimeProvider clock)
{
    private readonly TagList _RepoTag = new()
    {
        { ReviewForgeTelemetry.TagRepoId, request.Pr.RepositoryId },
        { "kind", request.Kind.ToString().ToLowerInvariant() },
    };
    private readonly long _RunStart = Stopwatch.GetTimestamp();
    private ReviewContext? _Context;
    private bool _OwnsClaim;
    private QueueLeaseHeartbeat? _Heartbeat;
    private Task? _HeartbeatTask;
    private readonly CancellationTokenSource _HeartbeatStop = new();

    /// <summary>False stops this consumer after host-shutdown failure persistence and cleanup.</summary>
    public async Task<bool> RunAsync(CancellationToken stoppingToken)
    {
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatStop = _HeartbeatStop;
        try
        {
            _Heartbeat = new QueueLeaseHeartbeat(queue.RenewClaim, lease, executionCancellation, clock);
            _HeartbeatTask = _Heartbeat.RunUntilCancelled(_HeartbeatStop.Token);
            if (!await PreflightAsync(executionCancellation.Token)) return true;
            await ExecuteAsync(executionCancellation.Token);
            await CompleteAsync();
        }
        catch (Exception ex) when (_Context is null)
        {
            tracker.Register(request);
            // Preflight is not execution: never replace an existing terminal result or
            // acknowledge a request whose durable status could not be established.
            logger.LogError(ex, "preflight failed for run {RunId}; durable records preserved and request left for reclamation", request.RunId);
            throw;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && _Heartbeat?.IsValid != false)
        {
            // Independent, bounded writes survive host cancellation; the startup reaper
            // handles a shell if shutdown has already torn down the store.
            tracker.Set(request.RunId, request.Pr, RunState.Failed, "cancelled by host shutdown", request.Kind);
            await PersistFailureAsync(TimeSpan.FromSeconds(5));
            return false;
        }
        catch (PrHeadChangedException ex)
        {
            // A force-push is a normal race, not an operational failure or permission to write to the new head.
            logger.LogInformation(
                "run {RunId} for {Pr} superseded mid-run (head moved from {Old} to {New})",
                request.RunId, request.Pr, ex.Expected, ex.Actual);
            tracker.Set(request.RunId, request.Pr, RunState.Failed, ex.Message, request.Kind);
            await PersistFailureAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex)
        {
            await FailAsync(ex);
        }
        finally
        {
            await CleanupAsync();
        }
        return true;
    }

    private async Task<bool> PreflightAsync(CancellationToken ct)
    {
        // Finalized is independent of diagnostic capture, expiry, emptiness and completeness.
        // Keep renewing during this read; transfer PR ownership only for unfinished work.
        if (store is IRunExecutionStore executions &&
            await executions.IsExecutionFinalizedAsync(request.RunId, ct))
        {
            var terminal = await store.GetRunAsync(request.RunId, ct);
            if (terminal?.CompletedAt is null)
                throw new InvalidOperationException("Finalized execution has no terminal run.");
            tracker.Set(request.RunId, request.Pr, terminal.Success ? RunState.Completed : RunState.Failed,
                kind: request.Kind);
            if (await AcknowledgeAsync())
                logger.LogInformation("run {RunId} already finalized; acknowledging reclaimed request", request.RunId);
            else
                logger.LogInformation("run {RunId} was finalized but its queue lease was lost before acknowledgement", request.RunId);
            return false;
        }

        if (!_Heartbeat!.IsValid)
        {
            logger.LogWarning("queue lease was lost during preflight for run {RunId}; leaving request for reclamation", request.RunId);
            return false;
        }
        if (!claims.TryClaimOrTransfer(request.Pr, request.RunId, request.RunId, lease.Token, out var holder))
        {
            if (holder == request.RunId)
                logger.LogInformation("leaving duplicate attempt {RunId} unacknowledged while its owner finishes", request.RunId);
            else
            {
                logger.LogInformation("skipping run {RunId} for {Pr}: claim held by {Holder}", request.RunId, request.Pr, holder);
                if (await AcknowledgeAsync())
                    tracker.Set(request.RunId, request.Pr, RunState.Skipped, "claim lost while queued", request.Kind);
            }
            return false;
        }

        _OwnsClaim = true;
        return true;
    }

    private async Task ExecuteAsync(CancellationToken ct)
    {
        tracker.Register(request);
        var heartbeat = _Heartbeat!;
        var ctx = new ReviewContext(request.Pr, clock.GetUtcNow(), request.RunId)
        {
            RunKind = request.Kind,
            PublishGuard = () => claims.IsHeldBy(request.Pr, request.RunId, lease.Token) && heartbeat.IsValid,
            EnqueueContext = request.EnqueueContext,
            Trigger = request.Trigger,
            ForceReview = request.ForceReview,
        };
        _Context = ctx;
        tracker.Set(request.RunId, request.Pr, RunState.Running, kind: request.Kind);
        logger.LogInformation("review run {RunId} started for {Pr}", request.RunId, request.Pr);
        ReviewTelemetry.ReviewsStarted.Add(1, _RepoTag);

        await pipelineBuilder.Build(request.Kind, request, ctx,
            new TrackedRunProgress(tracker, request.RunId)).RunAsync(ctx, ct);
        heartbeat.ThrowIfLost();
    }

    private async Task CompleteAsync()
    {
        var ctx = _Context!;
        if (!ctx.Terminated)
        {
            await FinalizeExecutionAsync(ctx, TimeSpan.FromSeconds(5));
            if (!_Heartbeat!.IsValid)
                logger.LogWarning("run {RunId} finalized but lost its queue lease; preserving the committed outcome for recovery", request.RunId);
        }
        else _Heartbeat!.ThrowIfLost();
        var state = ctx.Terminated ? RunState.Skipped : RunState.Completed;
        tracker.Set(request.RunId, request.Pr, state, ctx.TerminationReason, request.Kind);
        logger.LogInformation("run {RunId} {State}: {Reason}",
            request.RunId, state, ctx.TerminationReason ?? "ok");
        var tags = _RepoTag;
        tags.Add(ReviewForgeTelemetry.TagResult, ctx.Terminated ? "skipped" : "completed");
        ReviewTelemetry.ReviewsCompleted.Add(1, tags);
        ReviewTelemetry.ReviewDurationMilliseconds.Record(
            Stopwatch.GetElapsedTime(_RunStart).TotalMilliseconds, tags);
    }

    private async Task FailAsync(Exception failure)
    {
        if (_Heartbeat is { IsValid: false })
        {
            try { _Heartbeat.ThrowIfLost(); }
            catch (Exception leaseFailure) { failure = leaseFailure; }
        }
        if (_Context?.Terminated == true && _Heartbeat is { IsValid: false })
        {
            logger.LogWarning(failure, "run {RunId} lost its queue lease after a gate skip; leaving the request for reclamation", request.RunId);
            tracker.Remove(request.RunId);
        }
        else
        {
            logger.LogError(failure, "run {RunId} for {Pr} failed", request.RunId, request.Pr);
            tracker.Set(request.RunId, request.Pr, RunState.Failed, "internal error — see run log", request.Kind);
            var tags = _RepoTag;
            tags.Add(ReviewForgeTelemetry.TagResult, "failed");
            ReviewTelemetry.ReviewsCompleted.Add(1, tags);
            ReviewTelemetry.ReviewDurationMilliseconds.Record(
                Stopwatch.GetElapsedTime(_RunStart).TotalMilliseconds, tags);
            await PersistFailureAsync(TimeSpan.FromSeconds(5));
        }
    }

    private async Task<bool> AcknowledgeAsync()
    {
        _HeartbeatStop.Cancel();
        if (_HeartbeatTask is not null) await _HeartbeatTask.ConfigureAwait(false);
        return _Heartbeat is { IsValid: true } && queue.Acknowledge(_Heartbeat.CurrentLease);
    }

    private async Task CleanupAsync()
    {
        // Only started executions are acked here. Finalized preflight acks explicitly;
        // failed preflight remains reclaimable. Disposal and release still run if ack fails.
        _HeartbeatStop.Cancel();
        try
        {
            if (_HeartbeatTask is not null) await _HeartbeatTask.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (_Context is not null && !await AcknowledgeAsync())
                    logger.LogInformation("run {RunId} finished without owning its queue lease; request left for reclamation", request.RunId);
            }
            finally
            {
                try { _Context?.Dispose(); }
                finally
                {
                    if (_OwnsClaim) claims.Release(request.Pr, request.RunId, lease.Token);
                    else claims.Release(request.Pr, request.RunId);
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
        await executions.FinalizeExecutionAsync(ctx.RunId, clock.GetUtcNow(), token.Token);
    }

    /// <summary>Best-effort backoff record. Never throws; independent of the cancelled execution token.</summary>
    private async Task PersistFailureAsync(TimeSpan timeout)
    {
        var ctx = _Context;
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
                clock.GetUtcNow(),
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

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
        await foreach (var queuedRequest in queue.ReadAllAsync(stoppingToken))
        {
            var request = queuedRequest;
            using var runScope = logger.BeginScope(new Dictionary<string, object>
            {
                ["RunId"] = request.RunId,
                ["Repo"] = request.Pr.RepositoryId,
                ["PrId"] = request.Pr.PrId,
                ["Pr"] = request.Pr.ToString(),
            });

            // Durable requests may outlive this process and have no tracker entry yet.
            tracker.Register(request);

            var repoTag = new TagList {{ReviewForgeTelemetry.TagRepoId, request.Pr.RepositoryId}, {"kind", request.Kind.ToString().ToLowerInvariant()}};
            var runStart = Stopwatch.GetTimestamp();
            ReviewContext? ctx = null;
            QueueLeaseHeartbeat? lease = null;
            var executionFinalized = false;
            try
            {
                // A crash after execution finalization but before queue ack must not run the
                // same execution again. Finalized is independent of diagnostic capture,
                // expiry, emptiness and completeness. Check before execution claim validation:
                // a newer run may already hold the PR claim. Marker-only interruptions still resume.
                var sourceEnvelope = await store.GetSourcePublicationAsync(request.RunId, stoppingToken);
                if (sourceEnvelope is not null)
                {
                    if (sourceEnvelope.Snapshot.Run.Pr != request.Pr || sourceEnvelope.Format != 2
                        || sourceEnvelope.Snapshot.Request is not { Kind: RunKind.Review, AutomaticFixesEnabled: not null } original)
                        throw new InvalidOperationException("Unknown source execution format or original policy.");
                    request = request with { Kind = original.Kind, Trigger = Enum.Parse<EnqueueTrigger>(original.Trigger),
                        ForceReview = original.ForceReview, FixThreadId = original.FixThreadId,
                        EnqueuedAt = original.EnqueuedAt, HeadSha = original.RequestedHeadSha };
                }
                var checkpoint = store is IFixContinuationStore checkpoints
                    ? await checkpoints.GetFixContinuationAsync(request.RunId, stoppingToken) : null;
                if (sourceEnvelope is not null && checkpoint is not null)
                {
                    if (checkpoint.Selection.SourcePublicationRunId != sourceEnvelope.RunId)
                        throw new InvalidOperationException("Conflicting source authorities.");
                    checkpoint.Selection.ValidateSourceReference(sourceEnvelope);
                }
                if (checkpoint is { IsComplete: false, Selection.SourceReview: null, Selection.SourcePublicationRunId: null })
                    throw new InvalidOperationException("Pending checkpoint lacks frozen source publication context; refusing a review-model rerun.");
                // A fulfilled execution can finish its marker/ack even while a newer source owns the PR.
                if (sourceEnvelope is null && checkpoint is null
                    && (await store.GetRunAsync(request.RunId, stoppingToken))?.CompletedAt is null)
                {
                    var pendingSources = await store.GetPendingSourcePublicationsAsync(request.Pr, stoppingToken);
                    if (pendingSources.Any(e => e.RunId != request.RunId))
                    {
                        tracker.Set(request.RunId, request.Pr, RunState.Skipped, "pending source publication owns this PR", request.Kind);
                        queue.Acknowledge(request.RunId);
                        continue;
                    }
                    var pending = await queue.GetPendingAsync([request.Pr], stoppingToken);
                    var supersededByContinuation = false;
                    foreach (var queued in pending.Where(p => p.Request.RunId != request.RunId))
                    {
                        var older = store is IFixContinuationStore checkpointStore
                            ? await checkpointStore.GetFixContinuationAsync(queued.Request.RunId, stoppingToken) : null;
                        if (older is not { IsComplete: false }) continue;
                        tracker.Set(request.RunId, request.Pr, RunState.Skipped, "pending fix continuation owns this PR", request.Kind);
                        queue.Acknowledge(request.RunId);
                        supersededByContinuation = true;
                        break;
                    }
                    if (supersededByContinuation) continue;
                }
                if (sourceEnvelope is not { IsComplete: false } && checkpoint is not { IsComplete: false } && store is IRunExecutionStore executions)
                {
                    var finalized = await executions.IsExecutionFinalizedAsync(request.RunId, stoppingToken);
                    if (!finalized && (sourceEnvelope is { IsComplete: true } && checkpoint is null or { IsComplete: true }
                        || checkpoint is { IsComplete: true, Selection.SourceReview: not null }))
                    {
                        // Every external obligation is durably fulfilled. Only the independent marker remains;
                        // no PR mutation/claim acquisition or diagnostic write is needed to finish this crash gap.
                        using var completion = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                        completion.CancelAfter(TimeSpan.FromSeconds(5));
                        await executions.FinalizeExecutionAsync(request.RunId, _Clock.GetUtcNow(), completion.Token);
                        finalized = true;
                    }
                    if (finalized)
                    {
                        var terminal = await store.GetRunAsync(request.RunId, stoppingToken);
                        if (terminal?.CompletedAt is null)
                            throw new InvalidOperationException("Finalized execution has no terminal run.");
                        tracker.Set(request.RunId, request.Pr, terminal.Success ? RunState.Completed : RunState.Failed,
                            kind: request.Kind);
                        logger.LogInformation("run {RunId} already finalized; acknowledging reclaimed request", request.RunId);
                        queue.Acknowledge(request.RunId);
                        continue; // finally releases only this run's PR claim
                    }
                }
                if (checkpoint is { Selection.SourceReview: null, Selection.SourcePublicationRunId: null })
                    throw new InvalidOperationException("Checkpoint lacks source publication context; refusing a review-model rerun.");
                if (sourceEnvelope is null && checkpoint is null
                    && await store.GetRunAsync(request.RunId, stoppingToken) is { FindingObservations: not null })
                    throw new InvalidOperationException("Untracked source DATA has no known recovery authority; refusing reasoning replay.");

                // A restart clears in-process claims, not durable queued requests. Only unfinished
                // runs need an execution claim: re-claim if free, skip if another run holds it.
                if (!claims.IsHeldBy(request.Pr, request.RunId)
                    && !claims.TryClaim(request.Pr, request.RunId, out var holder))
                {
                    logger.LogInformation(
                        "skipping run {RunId} for {Pr}: claim lost while queued (held by {Holder})",
                        request.RunId, request.Pr, holder);
                    tracker.Set(request.RunId, request.Pr, RunState.Skipped, "claim lost while queued", request.Kind);
                    // The request was already dequeued (claimed) from the queue; without this
                    // ack a durable row would stay claimed and be reclaimed forever.
                    if (checkpoint is null && sourceEnvelope is null) queue.Acknowledge(request.RunId);
                    continue; // pending continuation remains durable and reclaimable
                }

                lease = new QueueLeaseHeartbeat(queue, request.RunId, TimeSpan.FromMinutes(3), _Clock);
                ctx = new ReviewContext(request.Pr, sourceEnvelope?.Snapshot.Run.StartedAt ?? _Clock.GetUtcNow(), request.RunId)
                {
                    RunKind = request.Kind,
                    PublishGuard = () => claims.IsHeldBy(request.Pr, request.RunId) && !lease.Lost,
                    EnqueueContext = request.EnqueueContext,
                    Trigger = request.Trigger,
                    ForceReview = request.ForceReview,
                    SourcePublication = sourceEnvelope,
                    ResumeSourcePublication = sourceEnvelope is not null,
                    FixContinuation = checkpoint,
                    ResumeFixContinuation = checkpoint?.Selection.SourceReview is not null,
                    SourceReviewPersisted = checkpoint is not null
                        && await store.GetRunAsync(request.RunId, stoppingToken) is { CompletedAt: not null } sourceRun
                        && (sourceRun.Success || checkpoint.Progress[0].SourceSuperseded),
                };

                tracker.Set(request.RunId, request.Pr, RunState.Running, kind: request.Kind);
                logger.LogInformation("review run {RunId} started for {Pr}", request.RunId, request.Pr);
                ReviewTelemetry.ReviewsStarted.Add(1, repoTag);

                // The PR reservation lasts until finally; only the durable 10-minute lease expires.
                using var runCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                ExceptionDispatchInfo? leaseFailure = null;
                async Task SuperviseLeaseAsync()
                {
                    try { await lease.RunUntilCancelled(heartbeatCts.Token).ConfigureAwait(false); }
                    catch (Exception ex)
                    {
                        leaseFailure = ExceptionDispatchInfo.Capture(ex);
                        // Lost is already set, so even cancellation-ignoring stages cannot publish.
                        try { await runCts.CancelAsync().ConfigureAwait(false); }
                        catch (Exception cancelEx) { logger.LogWarning(cancelEx, "run cancellation callback failed"); }
                    }
                }
                var heartbeat = SuperviseLeaseAsync();
                ExceptionDispatchInfo? pipelineFailure = null;
                try
                {
                    await pipelineBuilder.Build(request.Kind, request, ctx,
                        new TrackedRunProgress(tracker, request.RunId)).RunAsync(ctx, runCts.Token);
                    if (!ctx.Terminated)
                    {
                        if (await store.GetSourcePublicationAsync(request.RunId, runCts.Token) is { IsComplete: false })
                            throw new InvalidOperationException("Source publication obligations remain pending.");
                        if (store is IFixContinuationStore checkpointStore
                            && await checkpointStore.GetFixContinuationAsync(request.RunId, runCts.Token) is { IsComplete: false })
                            throw new InvalidOperationException("Fix output obligations remain pending.");
                        PublishGuardChecks.ThrowIfClaimLost(ctx, "before execution finalization");
                        await FinalizeExecutionAsync(ctx, TimeSpan.FromSeconds(5));
                        executionFinalized = true;
                    }
                }
                catch (Exception ex) { pipelineFailure = ExceptionDispatchInfo.Capture(ex); }
                finally
                {
                    heartbeatCts.Cancel();
                    await heartbeat.ConfigureAwait(false);
                }
                // A renewal failure must not become a host-shutdown cancellation or gate skip.
                if (leaseFailure is not null)
                {
                    if (pipelineFailure is not null && pipelineFailure.SourceException is not OperationCanceledException)
                    {
                        logger.LogError(leaseFailure.SourceException, "queue lease renewal also failed");
                        pipelineFailure.Throw();
                    }
                    leaseFailure.Throw();
                }
                pipelineFailure?.Throw();

                var state = ctx.Terminated ? RunState.Skipped
                    : ctx.SourcePublication?.Progress.SourceSuperseded == true || ctx.FixContinuation?.Progress[0].SourceSuperseded == true ? RunState.Failed : RunState.Completed;
                var reason = state == RunState.Failed
                    ? ctx.SourcePublication?.Progress.SummaryNotAttempted == true
                        ? "source publication abandoned before host write" : "source branch changed before publication"
                    : ctx.TerminationReason;
                tracker.Set(request.RunId, request.Pr, state, reason, request.Kind);
                logger.LogInformation("run {RunId} {State}: {Reason}",
                    request.RunId, state, reason ?? "ok");
                var tags = repoTag;
                tags.Add(ReviewForgeTelemetry.TagResult, state.ToString().ToLowerInvariant());
                ReviewTelemetry.ReviewsCompleted.Add(1, tags);
                ReviewTelemetry.ReviewDurationMilliseconds.Record(
                    Stopwatch.GetElapsedTime(runStart).TotalMilliseconds, tags);
            }
            catch (Exception ex) when (ctx is null)
            {
                // Preflight is not execution: never replace an existing terminal result or
                // acknowledge a request whose durable status could not be established.
                logger.LogError(ex, "preflight failed for run {RunId}; durable records preserved and request left for reclamation", request.RunId);
                throw;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested && lease?.Lost != true)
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
                logger.LogError(ex, "run {RunId} for {Pr} failed", request.RunId, request.Pr);
                // Raw exception messages can carry internal paths/URLs — keep detail in
                // the logs, expose a generic reason through the run-status API.
                tracker.Set(request.RunId, request.Pr, RunState.Failed, "internal error — see run log", request.Kind);
                var tags = repoTag;
                tags.Add(ReviewForgeTelemetry.TagResult, "failed");
                ReviewTelemetry.ReviewsCompleted.Add(1, tags);
                ReviewTelemetry.ReviewDurationMilliseconds.Record(
                    Stopwatch.GetElapsedTime(runStart).TotalMilliseconds, tags);
                await PersistFailureAsync(request, ctx, TimeSpan.FromSeconds(5));
            }
            finally
            {
                // Only executions we actually started are acked here. Successful preflight
                // of a finalized request acknowledges explicitly; failed preflight remains reclaimable.
                try
                {
                    if (ctx is not null)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        var pending = store is IFixContinuationStore checkpointStore
                            ? await checkpointStore.GetFixContinuationAsync(request.RunId, timeout.Token) : null;
                        var sourcePending = await store.GetSourcePublicationAsync(request.RunId, timeout.Token);
                        if ((sourcePending is null || ctx.PublishGuard?.Invoke() == true)
                            && ((sourcePending is null && pending is null) || (sourcePending is not { IsComplete: false }
                            && pending is not { IsComplete: false } && (executionFinalized
                            || (store is IRunExecutionStore executions
                                && await executions.IsExecutionFinalizedAsync(request.RunId, timeout.Token))))))
                            queue.Acknowledge(request.RunId);
                    }
                }
                finally
                {
                    try { ctx?.Dispose(); }
                    finally { claims.Release(request.Pr, request.RunId); }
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
        // Gate-terminated runs never persist, even if a concurrent lease failure changes status.
        if (ctx?.Terminated == true) return;
        try
        {
            using var timeoutCts = new CancellationTokenSource(timeout);
            var sourceEnvelope = await store.GetSourcePublicationAsync(request.RunId, timeoutCts.Token);
            if (sourceEnvelope is not null)
            {
                // DATA and in-flight output survive diagnostics failures; pending source never gets a completion marker.
                if (ctx is not null)
                {
                    try { await store.UpdateRunDiagnosticsAsync(request.RunId, ctx.SnapshotDiagnostics(), timeoutCts.Token); }
                    catch (Exception diagnosticsEx) { logger.LogWarning(diagnosticsEx, "failed to persist failure diagnostics for run {RunId}", request.RunId); }
                    var fixes = store is IFixContinuationStore sourceFixes
                        ? await sourceFixes.GetFixContinuationAsync(request.RunId, timeoutCts.Token) : null;
                    if (sourceEnvelope.IsComplete && fixes is not { IsComplete: false } && ctx.PublishGuard?.Invoke() == true)
                        await FinalizeExecutionAsync(ctx, timeout);
                }
                return;
            }
            // Source review payload/completion is independent of continuation failures and recovery contexts.
            if (store is IFixContinuationStore checkpointStore
                && await checkpointStore.GetFixContinuationAsync(request.RunId, timeoutCts.Token) is { } checkpoint)
            {
                // Optional journaling failure cannot erase source results or withhold a fulfilled execution's marker.
                if (checkpoint.IsComplete && ctx?.PublishGuard?.Invoke() == true)
                    await FinalizeExecutionAsync(ctx, timeout);
                return;
            }
            var durable = await store.GetRunAsync(request.RunId, timeoutCts.Token);
            if (durable is { Success: true, CompletedAt: not null })
            {
                if (ctx?.PublishGuard?.Invoke() == true) await FinalizeExecutionAsync(ctx, timeout);
                return;
            }
            await store.SaveRunAsync(durable is { FindingObservations: not null }
                ? durable with { CompletedAt = _Clock.GetUtcNow(), Success = false }
                : new ReviewRun(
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
            if (ctx is not null)
            {
                try
                {
                    using var diagnosticsCts = new CancellationTokenSource(timeout);
                    await store.UpdateRunDiagnosticsAsync(request.RunId, ctx.SnapshotDiagnostics(), diagnosticsCts.Token);
                }
                catch (Exception diagnosticsEx)
                {
                    logger.LogWarning(diagnosticsEx, "failed to persist failure diagnostics for run {RunId}", request.RunId);
                }
                await FinalizeExecutionAsync(ctx, timeout);
            }
        }
        catch (Exception storeEx)
        {
            logger.LogWarning(storeEx, "failed to persist failure record for run {RunId}", request.RunId);
        }
    }
}
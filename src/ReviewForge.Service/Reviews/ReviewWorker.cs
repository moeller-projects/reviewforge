using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Ports;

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
            using var runScope = logger.BeginScope(new Dictionary<string, object>
            {
                ["RunId"] = request.RunId,
                ["Repo"] = request.Pr.RepositoryId,
                ["PrId"] = request.Pr.PrId,
                ["Pr"] = request.Pr.ToString(),
            });

            var attempt = new ReviewAttempt(request, delivery.Lease, queue, tracker,
                pipelineBuilder, claims, store, logger, _Clock);
            if (!await attempt.RunAsync(stoppingToken)) return;
        }
    }
}

using System.Diagnostics;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

public sealed record DiscoverySchedulingResult(ReviewRequest? Request, string Reason);

/// <summary>Schedules assessed work. Every sweep gets an independent, atomically enforced enqueue budget.</summary>
public sealed class DiscoveryRunScheduler(
    IPullRequestSource source,
    IReviewQueue queue,
    RunTracker tracker,
    InFlightClaims claims,
    DiscoveryOptions options,
    ILogger<DiscoveryRunScheduler>? logger = null,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private readonly IPullRequestSource _Source = source;
    private readonly IReviewQueue _Queue = queue;
    private readonly RunTracker _Tracker = tracker;
    private readonly InFlightClaims _Claims = claims;
    private readonly DiscoveryOptions _Options = options;
    private readonly ILogger<DiscoveryRunScheduler>? _Logger = logger;

    public Batch BeginSweep() => new(this);

    public sealed class Batch
    {
        private readonly DiscoveryRunScheduler _Owner;
        private readonly object _Gate = new();
        private int _Accepted;

        internal Batch(DiscoveryRunScheduler owner) => _Owner = owner;

        public async Task<DiscoverySchedulingResult> ScheduleAsync(DiscoveryRunPlan plan, CancellationToken ct)
        {
            ReviewRequest request;
            lock (_Gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_Accepted >= _Owner._Options.MaxEnqueuesPerSweep) return new(null, "enqueue cap reached");
                var runId = Guid.NewGuid();
                var candidate = plan.Candidate;
                if (!_Owner._Claims.TryClaim(candidate.Key, runId, out _)) return new(null, "review already in flight");
                request = new(runId, candidate.Key, _Owner._Clock.GetUtcNow(), Activity.Current?.Context,
                    candidate.Pr.SourceCommitSha,
                    Trigger: plan.Command is null ? EnqueueTrigger.Discovery : EnqueueTrigger.ResolveCommand,
                    Kind: plan.Kind);
                // Register before the channel write so a fast consumer cannot resurrect a stale queued status.
                _Owner._Tracker.Register(request);
                EnqueueResult result;
                try
                {
                    result = _Owner._Queue.TryEnqueue(request);
                }
                catch (Exception ex)
                {
                    Rollback(request);
                    _Owner._Logger?.LogWarning(ex, "enqueue for {Pr} failed; claim and tracker entry rolled back", candidate.Key);
                    return new(null, "enqueue failed");
                }
                if (!result.Accepted)
                {
                    Rollback(request);
                    return new(null, "queue full");
                }
                _Accepted++;
                DiscoveryTelemetry.DiscoveryEnqueued.Add(1);
            }

            if (plan.Command is { } command)
            {
                try
                {
                    await _Owner._Source.ReplyToThreadAsync(request.Pr, command.ThreadId,
                        CommentFormatter.WithBotPreamble(ScribanTextTemplateRenderer.Default.Render(
                            "Comments/resolve-queued", new { RunId = request.RunId.ToString("D") })), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _Owner._Logger?.LogWarning(ex, "resolve command acknowledgment failed for {Pr} thread {ThreadId}",
                        request.Pr, command.ThreadId);
                }
            }
            return new(request, string.Empty);
        }

        private void Rollback(ReviewRequest request)
        {
            _Owner._Tracker.Remove(request.RunId);
            _Owner._Claims.Release(request.Pr, request.RunId);
        }
    }
}

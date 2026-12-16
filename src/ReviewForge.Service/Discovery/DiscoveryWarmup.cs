using System.Diagnostics;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

/// <summary>Optional bounded mirror prefetching; failed warmups never change scheduling outcomes.</summary>
public sealed class DiscoveryWarmup(DiscoveryOptions options, RepoCheckoutPool? pool = null,
    ILogger<DiscoveryWarmup>? logger = null)
{
    private readonly DiscoveryOptions _Options = options;
    private readonly RepoCheckoutPool? _Pool = pool;
    private readonly SemaphoreSlim? _Gate = pool is not null && options.WarmupEnabled
        ? new(Math.Max(1, options.WarmupConcurrency)) : null;

    public Batch BeginSweep() => new(this);

    public sealed class Batch
    {
        private readonly DiscoveryWarmup _Owner;
        private readonly object _Gate = new();
        private readonly List<Task> _Tasks = [];

        internal Batch(DiscoveryWarmup owner) => _Owner = owner;

        public void Schedule(PullRequestCandidate candidate, CancellationToken ct)
        {
            lock (_Gate)
            {
                if (_Owner._Gate is null || _Tasks.Count >= _Owner._Options.WarmupMaxPerSweep
                    || _Owner._Pool!.HasCheckout(candidate.Key.RepositoryId, candidate.Pr.SourceCommitSha)) return;
                _Tasks.Add(_Owner.WarmupAsync(candidate, ct));
            }
        }

        public Task CompleteAsync()
        {
            lock (_Gate) return Task.WhenAll(_Tasks.ToArray());
        }
    }

    private async Task WarmupAsync(PullRequestCandidate candidate, CancellationToken ct)
    {
        try
        {
            await _Gate!.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await _Pool!.WarmupAsync(candidate.Key.RepositoryId, candidate.Pr.CloneUrl,
                    candidate.Pr.TargetCommitSha, candidate.Pr.SourceCommitSha, ct).ConfigureAwait(false);
            }
            finally { _Gate.Release(); }
            _Pool.MarkWarmed(candidate.Key.RepositoryId, candidate.Pr.SourceCommitSha);
            DiscoveryTelemetry.DiscoveryWarmup.Add(1, new TagList { { ReviewForgeTelemetry.TagResult, "completed" } });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiscoveryTelemetry.DiscoveryWarmup.Add(1, new TagList { { ReviewForgeTelemetry.TagResult, "failed" } });
            logger?.LogWarning(ex, "mirror warmup for {Pr} failed; the run's own fetch remains the correctness path", candidate.Key);
        }
    }
}

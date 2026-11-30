using Microsoft.Extensions.Options;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>
/// Startup and periodic bounded cleanup, including when new capture is disabled.
/// Storage failures fault the hosted task and remain visible to the host; no detached work.
/// Read-time expiry remains authoritative while a cleanup backlog drains.
/// </summary>
public sealed class SessionTranscriptCleanupService(ISessionTranscriptStore store,
    IOptions<SessionTranscriptOptions> options, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batchSize = options.Value.CleanupBatchSize;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.Value.CleanupIntervalMinutes), clock);
        do
        {
            int expired;
            do
            {
                expired = await store.ExpireTranscriptsAsync(clock.GetUtcNow(), batchSize, stoppingToken)
                    .ConfigureAwait(false);
            } while (expired == batchSize && !stoppingToken.IsCancellationRequested);
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}

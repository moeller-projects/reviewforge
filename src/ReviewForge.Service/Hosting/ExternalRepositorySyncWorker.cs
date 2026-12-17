using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

/// <summary>Initial and hourly organization-wide cache synchronization, never a run gate.</summary>
public sealed class ExternalRepositorySyncWorker(
    ExternalRepositoryCache cache, TimeProvider clock, ILogger<ExternalRepositorySyncWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), clock);
        try
        {
            do
            {
                try
                {
                    await cache.RefreshAsync(stoppingToken);
                    logger.LogInformation("External repository synchronization pass completed; per-repository readiness and freshness are available through external_repo_list.");
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("External repository synchronization pass failed ({ErrorType}).", error.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}

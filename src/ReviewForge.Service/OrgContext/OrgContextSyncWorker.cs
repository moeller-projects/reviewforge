using Microsoft.Extensions.Options;
using ReviewForge.Core.OrgContext;

namespace ReviewForge.Service.OrgContext;

/// <summary>Refreshes organization context immediately, then on a bounded periodic schedule.</summary>
public sealed class OrgContextSyncWorker : BackgroundService
{
    private readonly Func<CancellationToken, Task> _Sync;
    private readonly TimeSpan _Interval;
    private readonly ILogger<OrgContextSyncWorker> _Logger;

    public OrgContextSyncWorker(OrgSyncService sync, IOptions<OrgContextOptions> options, ILogger<OrgContextSyncWorker> logger)
        : this(sync.SyncAsync, options.Value.SyncInterval, logger) { }

    public OrgContextSyncWorker(Func<CancellationToken, Task> sync, TimeSpan interval, ILogger<OrgContextSyncWorker> logger)
    {
        _Sync = sync;
        _Interval = interval;
        _Logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(_Interval);
        try
        {
            do
            {
                stoppingToken.ThrowIfCancellationRequested();
                try
                {
                    await _Sync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // Do not log exception messages: upstream errors can contain credentials.
                    _Logger.LogWarning("Organization context sync failed ({FailureType}); will retry next interval", ex.GetType().Name);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
    }
}

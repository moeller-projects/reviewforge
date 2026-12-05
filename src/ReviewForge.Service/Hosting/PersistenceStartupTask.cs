using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>Initializes the schema before workers and HTTP start, with host-startup cancellation.</summary>
public sealed class PersistenceStartupTask(IPersistenceInitializer initializer) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
        => initializer.InitializeAsync(cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

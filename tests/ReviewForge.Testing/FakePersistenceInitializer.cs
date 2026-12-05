using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakePersistenceInitializer : IPersistenceInitializer
{
    public int Calls { get; private set; }
    public bool ThrowOnInitialize { get; set; }

    public Task InitializeAsync(CancellationToken ct)
    {
        Calls++;
        ct.ThrowIfCancellationRequested();
        if (ThrowOnInitialize) throw new InvalidOperationException("Persistence initialization failed.");
        return Task.CompletedTask;
    }
}

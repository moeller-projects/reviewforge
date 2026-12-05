namespace ReviewForge.Core.Ports;

/// <summary>Initializes persistent storage before adapters are used.</summary>
public interface IPersistenceInitializer
{
    Task InitializeAsync(CancellationToken ct);
}

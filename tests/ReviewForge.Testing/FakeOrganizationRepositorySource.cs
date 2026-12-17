using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakeOrganizationRepositorySource : IOrganizationRepositorySource
{
    private int _Fetches;
    public OrganizationRepositoryInventory Inventory { get; set; } = new([], true);
    public int Fetches => _Fetches;
    public Exception? ThrowOnGetRepositories { get; set; }

    public Task<OrganizationRepositoryInventory> GetRepositoriesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Interlocked.Increment(ref _Fetches);
        return ThrowOnGetRepositories is { } error
            ? Task.FromException<OrganizationRepositoryInventory>(error)
            : Task.FromResult(Inventory with { Repositories = [.. Inventory.Repositories] });
    }
}

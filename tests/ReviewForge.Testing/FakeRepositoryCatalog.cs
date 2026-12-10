using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakeRepositoryCatalog : IRepositoryCatalog
{
    public List<RepositoryInfo> Repositories { get; set; } = [];
    public bool Complete { get; set; } = true;
    public IReadOnlyList<string> Warnings { get; set; } = [];
    public Exception? ThrowOnList { get; set; }

    public Task<RepositoryCatalog> ListRepositoriesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnList is { } error) return Task.FromException<RepositoryCatalog>(error);
        return Task.FromResult(new RepositoryCatalog([.. Repositories], Complete, Warnings));
    }
}

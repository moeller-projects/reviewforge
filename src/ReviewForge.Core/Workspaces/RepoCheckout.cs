namespace ReviewForge.Core.Workspaces;

/// <summary>A materialized repository checkout held by a run-scoped lease.</summary>
public sealed class RepoCheckout : IDisposable
{
    private readonly IDisposable _Lease;

    internal RepoCheckout(string path, IDisposable lease, Guid? privateRunId = null, string? repositoryId = null)
    {
        Path = path;
        _Lease = lease;
        PrivateRunId = privateRunId;
        RepositoryId = repositoryId;
    }

    public string Path { get; }
    public Guid? PrivateRunId { get; }
    public string? RepositoryId { get; }
    public bool IsPrivate => PrivateRunId is not null;
    public bool IsDisposed { get; private set; }

    // Accepted commit edits belong to the caller until commit/recovery; another Prepare must not refill them.
    internal bool HasPreparedCheckpointEdits { get; set; }

    public void Dispose()
    {
        IsDisposed = true;
        _Lease.Dispose();
    }
}

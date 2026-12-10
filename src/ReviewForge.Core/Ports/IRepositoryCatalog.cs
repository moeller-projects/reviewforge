namespace ReviewForge.Core.Ports;

public sealed record RepositoryInfo(
    string Org,
    string ProjectId,
    string ProjectName,
    string RepositoryId,
    string Name,
    string? DefaultBranch,
    string CloneUrl,
    long? SizeBytes,
    bool IsDisabled);

public sealed record RepositoryCatalog(
    IReadOnlyList<RepositoryInfo> Repositories,
    bool Complete,
    IReadOnlyList<string> Warnings);

/// <summary>Read-only enumeration of repositories visible to the configured credentials.</summary>
public interface IRepositoryCatalog
{
    Task<RepositoryCatalog> ListRepositoriesAsync(CancellationToken ct);
}

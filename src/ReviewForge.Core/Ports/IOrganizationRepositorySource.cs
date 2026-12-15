namespace ReviewForge.Core.Ports;

public sealed record OrganizationRepository(
    string Organization,
    string Project,
    string Id,
    string Name,
    string CloneUrl,
    string? DefaultBranch,
    string? HeadSha,
    bool AccessDenied = false,
    string? Error = null,
    string? ProjectId = null);

/// <summary>Identity-enumeration authority is independent of head readiness. Project scopes use
/// canonical provider IDs (names only when the provider supplies no ID), so renames cannot undo denial.</summary>
public sealed record OrganizationRepositoryInventory(
    IReadOnlyList<OrganizationRepository> Repositories,
    bool IsComplete,
    IReadOnlySet<string>? AuthoritativeProjects = null,
    IReadOnlySet<string>? DeniedProjects = null,
    bool AccessDenied = false);

public interface IOrganizationRepositorySource
{
    Task<OrganizationRepositoryInventory> GetRepositoriesAsync(CancellationToken ct);
}

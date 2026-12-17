namespace ReviewForge.Core.Ports;

public sealed record ExternalRepositoryInfo(
    string Organization, string Project, string Id, string Name, string? DefaultBranch,
    string? CommitSha, string State, DateTimeOffset? LastCheckedAt, DateTimeOffset? LastSyncedAt,
    string? Error, string? ProjectId = null);

/// <summary>Organization-scoped, read-only snapshots, isolated from PR-checkout eviction.</summary>
public interface IExternalRepositoryCache
{
    IReadOnlyList<ExternalRepositoryInfo> List(string organization, string excludedRepositoryId, string? excludedProject = null);
    IExternalRepositoryLease? Acquire(string organization, string excludedRepositoryId, string repositoryId, string? excludedProject = null);
}

/// <summary>Pins an immutable checkout only for the lifetime of one tool invocation.</summary>
public interface IExternalRepositoryLease : IDisposable
{
    string Root { get; }
    ExternalRepositoryInfo Info { get; }
}

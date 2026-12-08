namespace ReviewForge.Core.OrgContext;

public sealed record OrgManifestEntry(
    string RepositoryId, string ProjectName, string RepositoryName, string DefaultBranch,
    string? HeadSha, DateTimeOffset? SyncedAt, OrgSyncState State, string? Reason);

public enum OrgSyncState { Synced, Stale, Skipped, Failed }

public sealed record OrgManifest(int Version, DateTimeOffset GeneratedAt, IReadOnlyList<OrgManifestEntry> Entries)
{
    public static OrgManifest Empty { get; } = new(0, DateTimeOffset.MinValue, []);
}

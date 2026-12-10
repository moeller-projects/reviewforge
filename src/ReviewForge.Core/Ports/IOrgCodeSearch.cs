using ReviewForge.Core.OrgContext;

namespace ReviewForge.Core.Ports;

public sealed record OrgSearchQuery(string Pattern, string? Glob, string? RepositoryFilter, bool FixedString, int MaxHits);
public sealed record OrgSearchHit(string RepositoryId, string Path, int Line, string Text);
public sealed record OrgSearchResult(IReadOnlyList<OrgSearchHit> Hits, bool Truncated, string? Error);

/// <summary>Finds candidate locations in the repositories admitted by a pinned manifest.</summary>
/// <remarks>Hits are not pinned evidence: tools must reread the pinned blob and apply their read guard before exposing content.</remarks>
public interface IOrgCodeSearch
{
    Task<OrgSearchResult> SearchAsync(OrgSearchQuery query, OrgManifest pinned, CancellationToken ct = default);
}

using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Search;

/// <summary>Bounded candidate search; never supplies evidence directly to an agent.</summary>
public sealed class RipgrepOrgCodeSearch(IProcessRunner runner, string workspaceRoot, OrgContextPolicy policy) : IOrgCodeSearch
{
    public async Task<OrgSearchResult> SearchAsync(OrgSearchQuery query, OrgManifest pinned, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(query.Pattern) || query.MaxHits <= 0 || policy.MaxHitsPerSearch <= 0 ||
            policy.MaxFileBytes <= 0 || policy.SearchTimeoutSeconds <= 0 ||
            query.Glob is { } glob && (string.IsNullOrWhiteSpace(glob) || glob.Length > 256 || glob.StartsWith('!')))
            return new([], false, "Invalid organization search query or limits.");

        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in pinned.Entries)
        {
            if (entry.State is not (OrgSyncState.Synced or OrgSyncState.Stale) || entry.HeadSha is null ||
                !SafeId(entry.RepositoryId) || !Selected(entry, query.RepositoryFilter)) continue;
            roots.TryAdd(entry.RepositoryId, Path.GetFullPath(Path.Combine(workspaceRoot, "org", "trees", entry.RepositoryId)));
        }
        if (roots.Count == 0) return new([], false, null);

        var argv = RipgrepArgs.Build(query, roots.Values, policy);

        ProcessRunResult process;
        try
        {
            process = await runner.RunAsync(argv, Path.GetFullPath(workspaceRoot), TimeSpan.FromSeconds(policy.SearchTimeoutSeconds), ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception)
        {
            // Process exceptions/stderr can contain paths, arguments or secrets.
            return new([], false, "Organization search process could not be started or completed.");
        }
        ct.ThrowIfCancellationRequested();
        if (process.TimedOut) return new([], true, "Organization search timed out.");
        if (process.ExitCode is not (0 or 1)) return new([], process.OutputTruncated, "Organization search failed.");
        var parsed = RipgrepJsonParser.Parse(process.StandardOutput, roots, Math.Min(query.MaxHits, policy.MaxHitsPerSearch));
        return parsed with { Truncated = parsed.Truncated || process.OutputTruncated
            || parsed.Hits.GroupBy(h => (h.RepositoryId, h.Path)).Any(file => file.Count() >= 5) };
    }

    private static bool SafeId(string id) => id.Length > 0 && id is not ("." or "..") &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static bool Selected(OrgManifestEntry entry, string? filter) => string.IsNullOrEmpty(filter) ||
        string.Equals(entry.RepositoryId, filter, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entry.RepositoryName, filter, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entry.ProjectName, filter, StringComparison.OrdinalIgnoreCase) ||
        string.Equals($"{entry.ProjectName}/{entry.RepositoryName}", filter, StringComparison.OrdinalIgnoreCase);
}

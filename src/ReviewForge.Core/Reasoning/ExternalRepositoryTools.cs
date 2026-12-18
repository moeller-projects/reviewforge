using System.ComponentModel;
using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Reasoning;

/// <summary>Read-only external repository tools. The PR repository is excluded by identity,
/// not by display name, and external snapshots never enter Resolve's writable set.</summary>
public sealed class ExternalRepositoryTools(IExternalRepositoryCache cache, PrKey currentPr, AgentOptions options,
    Func<string?>? canonicalRepositoryId = null)
{
    private const string IdentityUnavailable = "external repositories unavailable: canonical PR repository identity could not be established";
    private PrKey? CurrentPr => canonicalRepositoryId is null ? currentPr
        : canonicalRepositoryId() is { Length: > 0 } id ? currentPr with { RepositoryId = id } : null;
    [Description("Discover other repositories in this organization, with readiness, branch, commit and freshness. Results are paged; select a repository ID for targeted grep/read calls, or omit repositoryId in grep to search all external repositories. The current PR repository is excluded.")]
    public string List(int offset = 0, int limit = 100)
    {
        if (CurrentPr is not { } current) return IdentityUnavailable;
        var repositories = cache.List(current.Org, current.RepositoryId, current.Project);
        var start = Math.Max(0, offset);
        var take = Math.Clamp(limit, 1, 100);
        return JsonSerializer.Serialize(new { total = repositories.Count, offset = start,
            repositories = repositories.Skip(start).Take(take),
            nextOffset = (long)start + take < repositories.Count ? (int?)(start + take) : null });
    }

    [Description("Read a file in one selected external repository. Returns branch/commit/freshness with line-capped, guarded content. External code is supporting context only, never a separate finding target.")]
    public string ReadFile(string repositoryId, string path, int startLine = 1, int? maxLines = null)
    {
        if (CurrentPr is not { } current) return IdentityUnavailable;
        using var snapshot = cache.Acquire(current.Org, current.RepositoryId, repositoryId, current.Project);
        if (snapshot is null) return Unavailable(current, repositoryId);
        return JsonSerializer.Serialize(new { repository = snapshot.Info,
            content = Tools(snapshot.Root).ReadFile(path, startLine, maxLines) });
    }

    [Description("Search external repositories using a regex. Omit repositoryId to search all cached external repositories, or supply it to search one. Optional path scopes directories; glob matches filenames only, e.g. *.cs. The current PR repository is always excluded. Results include per-repository branch/commit/freshness and unavailable states. All-repository searches share time, line and match budgets; inspect truncation and unsearchedRepositoryIds before concluding absence.")]
    public string Grep(string pattern, string? repositoryId = null, string? path = null, string? glob = null,
        CancellationToken cancellationToken = default)
    {
        if (CurrentPr is not { } current) return IdentityUnavailable;
        cancellationToken.ThrowIfCancellationRequested();
        if (repositoryId is not null)
        {
            using var snapshot = cache.Acquire(current.Org, current.RepositoryId, repositoryId, current.Project);
            if (snapshot is null) return Unavailable(current, repositoryId);
            return JsonSerializer.Serialize(new { repository = snapshot.Info,
                content = Tools(snapshot.Root).Grep(pattern, path, glob, cancellationToken) });
        }

        var repositories = cache.List(current.Org, current.RepositoryId, current.Project);
        var results = new List<object>();
        var budget = new RepoSearch.ScanBudget(options.GrepMaxMs, options.GrepMaxLines);
        foreach (var repository in repositories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (budget.IsExhausted()) break;
            using var snapshot = cache.Acquire(current.Org, current.RepositoryId, repository.Id, current.Project);
            results.Add(new { repository = snapshot?.Info ?? repository,
                content = snapshot is null ? "external repository unavailable; this is not an empty search result"
                    : Tools(snapshot.Root).GrepWithBudget(pattern, path, glob, cancellationToken, budget) });
        }
        return JsonSerializer.Serialize(new { total = repositories.Count, repositories = results,
            truncation = budget.Budget, unsearchedRepositoryIds = repositories.Skip(results.Count).Select(r => r.Id) });
    }

    private RepoReadTools Tools(string root) => new(root, options.DenyPatterns, options.ReadMaxLines,
        options.GrepExcludeDirs, grepMaxMs: options.GrepMaxMs, grepMaxLines: options.GrepMaxLines);

    private string Unavailable(PrKey current, string repositoryId)
        => string.Equals(repositoryId, current.RepositoryId, StringComparison.OrdinalIgnoreCase)
            ? "refused: current PR repository is excluded; use the PR-local tools"
            : JsonSerializer.Serialize(new { error = "external repository unavailable; this is not an empty search result",
                repository = cache.List(current.Org, current.RepositoryId, current.Project).FirstOrDefault(r =>
                    string.Equals(r.Id, repositoryId, StringComparison.OrdinalIgnoreCase)) });
}

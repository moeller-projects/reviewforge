using ReviewForge.Core.Ports;

namespace ReviewForge.Core.OrgContext;

public enum OrgSyncActionKind { Clone, Update, Remove, Skip }
public sealed record OrgSyncAction(string RepositoryId, OrgSyncActionKind Kind, RepositoryInfo? Repository, string? Reason);
public sealed record OrgSyncPlan(IReadOnlyList<OrgSyncAction> Actions);

/// <summary>Catalog failure must never authorize deletion of previously indexed repositories.</summary>
public static class OrgSyncPlanner
{
    public static OrgSyncPlan Plan(RepositoryCatalog catalog, OrgManifest manifest, OrgContextPolicy policy)
    {
        var previous = manifest.Entries.ToDictionary(e => e.RepositoryId, StringComparer.OrdinalIgnoreCase);
        var actions = new List<OrgSyncAction>();
        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var repo in catalog.Repositories)
        {
            if (!listed.Add(repo.RepositoryId)) continue;
            var excluded = policy.ExcludeProjects.Contains(repo.ProjectName, StringComparer.OrdinalIgnoreCase)
                || policy.ExcludeRepositories.Contains(repo.RepositoryId, StringComparer.OrdinalIgnoreCase)
                || policy.ExcludeRepositories.Contains($"{repo.ProjectName}/{repo.Name}", StringComparer.OrdinalIgnoreCase);
            var reason = repo.IsDisabled ? "disabled" : excluded ? "excluded" : string.IsNullOrWhiteSpace(repo.DefaultBranch)
                ? "no-default-branch" : repo.SizeBytes > policy.MaxRepositorySizeMb * 1024L * 1024 ? "too-large" : null;
            if (reason is not null)
            {
                if (previous.ContainsKey(repo.RepositoryId) && catalog.Complete)
                    actions.Add(new(repo.RepositoryId, OrgSyncActionKind.Remove, repo, reason));
                else
                    actions.Add(new(repo.RepositoryId, OrgSyncActionKind.Skip, repo, reason));
            }
            else actions.Add(new(repo.RepositoryId, previous.ContainsKey(repo.RepositoryId) ? OrgSyncActionKind.Update : OrgSyncActionKind.Clone, repo, null));
        }
        if (catalog.Complete)
            foreach (var entry in manifest.Entries.Where(e => !listed.Contains(e.RepositoryId)))
                actions.Add(new(entry.RepositoryId, OrgSyncActionKind.Remove, null, "not-in-catalog"));
        return new(actions.OrderBy(a => previous.GetValueOrDefault(a.RepositoryId)?.SyncedAt ?? DateTimeOffset.MinValue).ToArray());
    }
}

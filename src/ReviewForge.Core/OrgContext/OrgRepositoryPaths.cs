using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.OrgContext;

public static class OrgRepositoryPaths
{
    public static string TreePath(string workspaceRoot, string repositoryId)
    {
        if (string.IsNullOrEmpty(repositoryId) || repositoryId is "." or ".."
            || repositoryId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw new ArgumentException("Repository ID must be a safe single path component.", nameof(repositoryId));
        return Path.Combine(workspaceRoot, "org", "trees", repositoryId);
    }

    // Match the existing checkout pool's mirror naming; do not create a second mirror.
    public static string MirrorPath(string workspaceRoot, string repositoryId)
        => Path.Combine(workspaceRoot, "mirror", RepoCheckoutPool.KeyComponent(repositoryId));
}

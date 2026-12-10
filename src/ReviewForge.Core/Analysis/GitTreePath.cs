namespace ReviewForge.Core.Analysis;

/// <summary>Platform-independent paths inside immutable Git trees, not OS paths.</summary>
public static class GitTreePath
{
    public static string Normalize(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        path = path.Replace('\\', '/');
        if (path.StartsWith('/') || path.Any(c => char.IsControl(c) || c == ':'))
            throw new ArgumentException("A relative Git tree path is required.", nameof(path));
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Contains(".."))
            throw new ArgumentException("Parent traversal is forbidden.", nameof(path));
        return string.Join('/', parts.Where(p => p != "."));
    }

    public static void ValidateCommitSha(string commitSha)
    {
        if (commitSha is null || commitSha.Length != 40 || !commitSha.All(char.IsAsciiHexDigit))
            throw new ArgumentException("A full 40-digit commit SHA is required, not a ref or revision expression.", nameof(commitSha));
    }
}

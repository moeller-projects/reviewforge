using System.ComponentModel;
using System.Text;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Reasoning;

/// <summary>
/// Read-only, in-process filesystem tools for the agent. Rooted at the repository
/// checkout, escape-proof (path containment enforced), deny-regex for secrets and
/// credentials (.git, .env, private keys, cert/keystore material, kube/cloud/CI
/// credentials, environment-specific settings), line-capped reads. No shell tool exists.
/// </summary>
public class RepoReadTools
{
    public const int DefaultMaxLines = 2000;
    public const int MaxMatches = 200;

    /// <summary>Per-file size cap for Grep; larger files are skipped (generated/minified output).</summary>
    public const long DefaultMaxGrepFileBytes = 1_048_576;

    /// <summary>Aggregate wall-clock budget (ms) for one Grep call; the scan aborts with a
    /// truncation marker when exceeded.</summary>
    public const int DefaultGrepMaxMs = 10_000;

    /// <summary>Aggregate line budget for one Grep call.</summary>
    public const int DefaultGrepMaxLines = 200_000;

    private static readonly string[] DefaultExcludeDirs =
    [
        "bin", "obj", "node_modules", ".git", ".vs", "packages",
    ];

    private readonly RepoPathGuard _Guard;
    private readonly RepoSearch _Search;
    private readonly int _MaxLines;
    private readonly string? _DiffText;
    private readonly DiffIndex? _Diff;
    private IReadOnlyList<DiffBlock>? _DiffBlocks;

    private string Root => _Guard.Root;

    /// <summary>Maximum characters returned by <see cref="FileDiff"/>.</summary>
    public const int MaxFileDiffChars = 20_000;

    /// <summary>Maximum unchanged-file references returned by <see cref="FindReferences"/>.</summary>
    public const int MaxReferenceResults = 20;

    /// <summary>Maximum serialized reference-search response size.</summary>
    public const int MaxReferenceChars = 20_000;

    /// <summary>Creates repository-scoped read and search tools.</summary>
    public RepoReadTools(
        string rootDir,
        IEnumerable<string>? denyPatterns = null,
        int maxLines = DefaultMaxLines,
        IEnumerable<string>? excludeDirs = null,
        long maxGrepFileBytes = DefaultMaxGrepFileBytes,
        int grepMaxMs = DefaultGrepMaxMs,
        int grepMaxLines = DefaultGrepMaxLines,
        string? diffText = null,
        IReadOnlySet<string>? changedFiles = null,
        DiffIndex? diff = null)
    {
        if (grepMaxMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(grepMaxMs), grepMaxMs, "Grep time budget must be positive.");
        }

        if (grepMaxLines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(grepMaxLines), grepMaxLines, "Grep line budget must be positive.");
        }

        _Guard = new RepoPathGuard(rootDir, denyPatterns);
        _MaxLines = maxLines;
        _Search = new RepoSearch(_Guard, excludeDirs ?? DefaultExcludeDirs, maxGrepFileBytes,
            grepMaxMs, grepMaxLines, changedFiles, ReadLinesSafe);
        _DiffText = diffText;
        _Diff = diff;
    }

    /// <summary>Shows the diff hunks for one changed file.</summary>
    [Description("Show this pull request's diff hunks for one changed file (what changed, not "
                 + "just the current content). Works for deleted files, which repo_read_file cannot serve.")]
    public string FileDiff([Description("File path relative to repo root")] string path)
    {
        var relative = RepoPath.Normalize(path);
        if (_Guard.IsDenied(relative))
        {
            return $"access denied: {path}";
        }

        if (_Diff?.NonReviewableFiles.TryGetValue(relative, out var kind) == true)
        {
            return $"no text diff for '{relative}' ({kind} change)";
        }

        _DiffBlocks ??= DiffBlockSplit.Split(_DiffText ?? string.Empty);
        var block = _DiffBlocks.FirstOrDefault(b =>
            b.File is not null && string.Equals(RepoPath.Normalize(b.File), relative, RepoPath.PathComparison));
        if (block.File is null)
        {
            return $"no diff for '{path}' — not a changed file in this pull request";
        }

        var text = PromptText.Clean(block.Text);
        return text.Length <= MaxFileDiffChars
            ? text
            : text[..MaxFileDiffChars] + "\n…[file diff truncated — use repo_read_file for full content]";
    }


    [Description("List files and directories under a path in the repository.")]
    public string List([Description("Directory path relative to repo root; empty for root")] string? path = null)
    {
        var dir = Resolve(path, out var error);
        if (dir is null)
        {
            return error!;
        }

        if (!Directory.Exists(dir))
        {
            return $"not a directory: {path}";
        }

        var sb = new StringBuilder();
        var (rootReal, rootLinks) = _Guard.ResolveRoot();
        var entries = Directory.GetFileSystemEntries(dir)
            .Select(e => (abs: e, rel: Path.GetRelativePath(Root, e).Replace('\\', '/')))
            .Where(e => !_Guard.IsDenied(e.rel) && !_Guard.IsResolvedDenied(e.abs, rootReal, rootLinks))
            .Select(e => e.rel)
            .Order(StringComparer.OrdinalIgnoreCase)
            .Take(MaxMatches)
            .ToList();

        foreach (var entry in entries)
        {
            sb.AppendLine(entry);
        }

        return entries.Count == 0 ? "(empty)" : sb.ToString();
    }

    [Description("Read a file from the repository (line-capped). Binary and denied files are refused.")]
    public string ReadFile(
        [Description("File path relative to repo root")]
        string path,
        [Description("1-based first line to read")]
        int startLine = 1,
        [Description("Maximum number of lines")]
        int? maxLines = null)
    {
        var file = Resolve(path, out var error);
        if (file is null)
        {
            return error!;
        }

        if (!File.Exists(file))
        {
            return $"not found: {path}";
        }

        var start = Math.Max(1, startLine);
        var take = Math.Min(maxLines ?? _MaxLines, _MaxLines);
        var sb = new StringBuilder();
        var lineNo = 0;
        var emitted = 0;
        try
        {
            foreach (var line in ReadLinesSafe(file))
            {
                lineNo++;
                if (line.Contains('\0'))
                {
                    return "refused: binary file";
                }

                if (lineNo >= start && emitted < take)
                {
                    sb.Append(lineNo).Append(": ").AppendLine(line);
                    emitted++;
                }
            }
        }
        catch (IOException ex)
        {
            return $"unreadable: {ex.Message}";
        }

        if (emitted == 0 && lineNo < start)
        {
            return $"file has {lineNo} lines; startLine {start} is out of range";
        }

        if (lineNo >= start + emitted)
        {
            sb.AppendLine($"…[{lineNo - (start - 1 + emitted)} more lines]");
        }

        return sb.ToString();
    }

    [Description("Search file contents for a regex pattern. Returns matching lines with file and line number. "
                 + "Stops with a \"…[truncated: budget-time]\" or \"…[truncated: budget-lines]\" marker when the aggregate "
                 + "time/line budget is reached — narrow the pattern or path and retry. \"…[pattern-fallback]\" means the "
                 + "pattern needed lookarounds/backreferences, so it runs with a per-line timeout instead of the "
                 + "linear-time engine.")]
    public string Grep(
        [Description("Regex pattern")] string pattern,
        [Description("Subdirectory to search; empty for whole repo")]
        string? path = null,
        [Description("Optional filename-only glob, e.g. *.cs; use path for directories")]
        string? glob = null,
        CancellationToken cancellationToken = default)
        => _Search.Grep(pattern, path, glob, cancellationToken);

    internal string GrepWithBudget(string pattern, string? path, string? glob,
        CancellationToken cancellationToken, RepoSearch.ScanBudget budget)
        => _Search.Grep(pattern, path, glob, cancellationToken, budget);

    /// <summary>Finds usages of an identifier across unchanged repository files.</summary>
    [Description("Find usages of an identifier across the repository's unchanged files. Use "
                 + "BEFORE claiming code is unused, unreferenced, or signature-mismatched. Files changed "
                 + "in this PR are excluded — inspect them with repo_file_diff / repo_read_file.")]
    public string FindReferences(
        [Description("Identifier to find (e.g. ParseConfig or Config.Parse)")]
        string identifier,
        CancellationToken cancellationToken = default)
        => _Search.FindReferences(identifier, cancellationToken);

    /// <summary>Resolves a repo-relative path to an absolute path inside the root; null + error when denied or escaping.</summary>
    private string? Resolve(string? relativePath, out string? error)
        => _Guard.Resolve(relativePath, out error);

    /// <summary>Streaming read seam for tests — production reads line-by-line without materializing the file.</summary>
    protected virtual IEnumerable<string> ReadLinesSafe(string file)
    {
        using var reader = new StreamReader(file);
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }
}
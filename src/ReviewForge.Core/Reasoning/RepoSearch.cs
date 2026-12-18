using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using static ReviewForge.Core.Reasoning.RepoReadTools;

namespace ReviewForge.Core.Reasoning;

/// <summary>Repository search implementation for the read-only agent tools.</summary>
/// <remarks>
/// Direct System.IO stays within RepoReadTools' checkout-read exception (see IWorkspaceFs).
/// Reads use the facade's streaming delegate; mutable scan state belongs to each call.
/// </remarks>
internal sealed class RepoSearch(
    RepoPathGuard guard,
    IEnumerable<string> excludeDirs,
    long maxFileBytes,
    int maxMs,
    int maxLines,
    IReadOnlySet<string>? changedFiles,
    Func<string, IEnumerable<string>> readLines)
{
    private readonly HashSet<string> _ExcludeDirs = new(excludeDirs, StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlySet<string> _ChangedFiles = changedFiles is null
        ? new HashSet<string>(RepoPath.PathComparer)
        : changedFiles.Select(RepoPath.Normalize).ToHashSet(RepoPath.PathComparer);

    private string Root => guard.Root;

    public string Grep(string pattern, string? path, string? glob, CancellationToken cancellationToken,
        ScanBudget? budget = null)
    {
        if (glob is not null && (glob.Contains('/') || glob.Contains('\\')))
            return "invalid glob: use path for directories and a filename-only glob (for example *.cs)";

        Regex matcher;
        var patternFallback = false;
        try
        {
            // Linear-time first; unsupported lookarounds/backreferences get a bounded timeout.
            matcher = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
        }
        catch (NotSupportedException)
        {
            patternFallback = true;
            matcher = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        }
        catch (ArgumentException ex)
        {
            return $"invalid pattern: {ex.Message}";
        }

        var dir = guard.Resolve(path, out var error);
        if (dir is null)
        {
            return error!;
        }

        if (!Directory.Exists(dir))
        {
            return $"not a directory: {path}";
        }

        var sb = new StringBuilder();
        var matches = 0;
        var (rootReal, rootLinks) = guard.ResolveRoot();
        var scan = budget ?? new ScanBudget(maxMs, maxLines);
        foreach (var file in EnumerateSearchableFiles(dir, glob ?? "*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = file.FullName;
            var rel = Path.GetRelativePath(Root, full).Replace('\\', '/');
            if (guard.IsDenied(rel))
            {
                continue;
            }

            try
            {
                if (!PathContainment.IsContained(Root, full))
                {
                    continue; // escaping
                }

                // Enumeration never traverses reparse directories; only linked files need
                // real-path resolution to reapply containment and the target's deny policy.
                if ((file.LinkTarget is not null && guard.IsResolvedDenied(full, rootReal, rootLinks))
                    || file.Length > maxFileBytes)
                {
                    continue;
                }

                foreach (var (lineNo, line) in ScanLines(full, scan, countBeforeBudgetCheck: true, cancellationToken))
                {
                    if (matcher.IsMatch(line))
                    {
                        sb.Append(rel).Append(':').Append(lineNo).Append(": ").AppendLine(line.Trim());
                        matches++;
                        if (scan.RecordMatch())
                        {
                            sb.AppendLine("…[match cap reached]");
                            return AppendTrailers(sb, patternFallback);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // File vanished or became unreadable mid-scan — skip it.
            }

            if (scan.Budget is not null)
            {
                break;
            }
        }

        if (matches == 0 && scan.Budget is null)
        {
            return "no matches";
        }

        if (scan.Budget is not null)
        {
            sb.AppendLine($"…[truncated: {scan.Budget}]");
        }

        return AppendTrailers(sb, patternFallback);
    }

    public string FindReferences(string identifier, CancellationToken cancellationToken)
    {
        if (!ReferenceScanner.IsValidIdentifier(identifier))
        {
            return "invalid identifier";
        }

        var sb = new StringBuilder();
        var shown = 0;
        var total = 0;
        var changedHits = 0;
        var (rootReal, rootLinks) = guard.ResolveRoot();
        var scan = new ScanBudget(maxMs, maxLines);
        foreach (var file in EnumerateSearchableFiles(Root, "*"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = file.FullName;
            var rel = RepoPath.Normalize(Path.GetRelativePath(Root, full).Replace('\\', '/'));
            if (guard.IsDenied(rel)
                || (file.LinkTarget is not null && guard.IsResolvedDenied(full, rootReal, rootLinks))
                || file.Length > maxFileBytes)
            {
                continue;
            }

            var changed = _ChangedFiles.Contains(rel);
            try
            {
                foreach (var (lineNo, line) in ScanLines(full, scan, countBeforeBudgetCheck: false, cancellationToken))
                {
                    foreach (var _ in ReferenceScanner.ScanLines([line], identifier))
                    {
                        if (changed)
                        {
                            changedHits++;
                        }
                        else
                        {
                            total++;
                        }

                        if (!changed && shown < MaxReferenceResults)
                        {
                            sb.Append(rel).Append(':').Append(lineNo).Append(": ")
                                .AppendLine(PromptText.Clean(line.Trim()));
                            shown++;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // File vanished or became unreadable during the scan.
            }

            if (scan.Budget is not null)
            {
                break;
            }
        }

        if (total == 0 && changedHits == 0 && scan.Budget is null)
        {
            return "no references";
        }

        if (scan.Budget is not null)
        {
            sb.AppendLine($"…[truncated: {scan.Budget}]");
        }

        if (total > 0 || changedHits > 0)
        {
            sb.Append(total).Append(", showing first ").Append(MaxReferenceResults).Append(" references");
            if (changedHits > 0)
            {
                sb.Append(" (+").Append(changedHits).Append(" in PR-changed files)");
            }

            sb.AppendLine();
        }

        var output = sb.ToString();
        if (output.Length <= MaxReferenceChars)
        {
            return output;
        }

        const string marker = "…[truncated: result-chars]\n";
        return output[..(MaxReferenceChars - marker.Length)] + marker;
    }

    private static string AppendTrailers(StringBuilder sb, bool patternFallback)
    {
        if (patternFallback)
        {
            sb.AppendLine("…[pattern-fallback]");
        }

        return sb.ToString();
    }

    private IEnumerable<(int LineNo, string Line)> ScanLines(
        string file, ScanBudget scan, bool countBeforeBudgetCheck, CancellationToken cancellationToken)
    {
        var lineNo = 0;
        foreach (var line in readLines(file))
        {
            // Grep counts the boundary line before checking; references may match it.
            if (countBeforeBudgetCheck)
            {
                lineNo++;
                scan.TotalLines++;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (scan.IsExhausted())
            {
                yield break;
            }

            if (!countBeforeBudgetCheck)
            {
                lineNo++;
                scan.TotalLines++;
            }

            if (line.Contains('\0'))
            {
                yield break;
            }

            yield return (lineNo, line);
        }
    }

    /// <summary>Per-call aggregate budget; line count includes binary lines and changed files.</summary>
    internal sealed class ScanBudget(int maxMs, int maxLines)
    {
        private readonly Stopwatch _Stopwatch = Stopwatch.StartNew();
        private int _Matches;
        public int TotalLines { get; set; }
        public string? Budget { get; private set; }

        public bool RecordMatch()
        {
            if (++_Matches < MaxMatches) return false;
            Budget = "budget-matches";
            return true;
        }

        public bool IsExhausted()
        {
            if (Budget is not null) return true;
            if (TotalLines >= maxLines || _Stopwatch.ElapsedMilliseconds >= maxMs)
            {
                Budget = TotalLines >= maxLines ? "budget-lines" : "budget-time";
                return true;
            }

            return false;
        }
    }

    /// <summary>Never descends into excluded or reparse directories; FileInfo reuses enumeration stat.</summary>
    private IEnumerable<FileInfo> EnumerateSearchableFiles(string startDir, string glob)
    {
        var pending = new Stack<string>();
        pending.Push(startDir);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] subdirs;
            FileInfo[] files;
            try
            {
                subdirs = Directory.GetDirectories(current);
                files = new DirectoryInfo(current).GetFiles(glob);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var sub in subdirs)
            {
                if (_ExcludeDirs.Contains(Path.GetFileName(sub)))
                {
                    continue;
                }

                // A reparse directory can escape lexical containment.
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                {
                    continue;
                }

                pending.Push(sub);
            }

            foreach (var file in files)
            {
                yield return file;
            }
        }
    }
}

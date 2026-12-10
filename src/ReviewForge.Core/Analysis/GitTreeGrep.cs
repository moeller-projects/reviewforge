using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Analysis;

/// <summary>Shared bounded search policy; callers supply lazy immutable blobs without IO in Core.</summary>
public static class GitTreeGrep
{
    public static GitTreeGrepResult Search(
        IEnumerable<(string Path, long Size, Func<long, GitBlobRead> Read)> files,
        string pattern, string? glob, GitGrepBudget budget, CancellationToken ct, Stopwatch? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxMatches);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxFileBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.MaxTotalLines);
        ArgumentOutOfRangeException.ThrowIfNegative(budget.WallTimeMs);
        ct.ThrowIfCancellationRequested();
        clock ??= Stopwatch.StartNew();
        var hits = new List<GitTreeGrepHit>();
        string? reason = null;
        Regex regex;
        Regex? filter;
        try
        {
            var timeout = TimeSpan.FromMilliseconds(Math.Clamp(budget.WallTimeMs, 1, 1000));
            regex = new Regex(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, timeout);
            filter = glob is null ? null : new Regex(GlobPattern(glob), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant, timeout);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return new(hits, false, null, "Invalid or unsupported regular expression/glob.");
        }
        long lines = 0;
        try
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (clock.ElapsedMilliseconds >= budget.WallTimeMs) { reason = "wall_time"; break; }
                if (filter is not null && !filter.IsMatch(file.Path)) continue;
                if (hits.Count >= budget.MaxMatches) { reason = "max_matches"; break; }
                if (file.Size > budget.MaxFileBytes) { reason ??= "max_file_bytes"; continue; }
                var blob = file.Read(budget.MaxFileBytes);
                if (blob.IsBinary) continue;
                using var reader = new StringReader(blob.Text);
                var number = 0;
                while (reader.ReadLine() is { } line)
                {
                    ct.ThrowIfCancellationRequested();
                    if (clock.ElapsedMilliseconds >= budget.WallTimeMs) return new(hits, true, "wall_time");
                    if (lines >= budget.MaxTotalLines) return new(hits, true, "max_total_lines");
                    lines++;
                    number++;
                    if (!regex.IsMatch(line)) continue;
                    if (hits.Count >= budget.MaxMatches) return new(hits, true, "max_matches");
                    hits.Add(new(file.Path, number, line));
                }
            }
        }
        catch (RegexMatchTimeoutException) { return new(hits, true, "wall_time"); }
        if (clock.ElapsedMilliseconds >= budget.WallTimeMs) reason = "wall_time";
        return new(hits, reason is not null, reason);
    }

    // Glob paths are repository-relative: * excludes '/', ** crosses it, **/ also matches root.
    private static string GlobPattern(string glob)
    {
        var result = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            if (glob[i] == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                i++;
                if (i + 1 < glob.Length && glob[i + 1] == '/') { result.Append("(.*/)?"); i++; }
                else result.Append(".*");
            }
            else if (glob[i] == '*') result.Append("[^/]*");
            else if (glob[i] == '?') result.Append("[^/]");
            else result.Append(Regex.Escape(glob[i].ToString()));
        }
        return result.Append('$').ToString();
    }
}

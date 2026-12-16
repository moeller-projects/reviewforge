using System.ComponentModel;
using System.Text;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Core.Editing;

/// <summary>
/// Hash-anchored line editor for checkout files. Direct System.IO by design — same
/// exception as RepoReadTools/ValidateFindingsStage (see the IWorkspaceFs scope note).
/// All paths pass <see cref="RepoPathGuard"/> (containment + deny). Writes are
/// additionally restricted to the Resolve run's commenter-authorized, anchored writable set.
/// Refusal parity with <see cref="RepoReadTools.ReadFile"/> (binary,
/// unreadable, missing). Files whose terminators are neither >90% LF nor >90% CRLF are
/// refused for editing. Writes are atomic (temp file in the same directory + move).
/// </summary>
public class HashLineEditor
{
    public const int MaxLines = RepoReadTools.DefaultMaxLines;

    private readonly RepoPathGuard _Guard;
    private readonly HashSet<string> _Writable;
    private readonly EditSessionChanges _Sessions = new();
    private readonly EditFileSnapshots _Snapshots = new();

    /// <summary>Per-line hash function; the test seam counts computations. Production is
    /// always <see cref="HashLine.Of"/>.</summary>
    internal Func<string, string> HashFunction { get; set; } = HashLine.Of;

    public HashLineEditor(RepoPathGuard guard, IReadOnlySet<string> writableRelativePaths)
    {
        _Guard = guard;
        _Writable = new HashSet<string>(
            writableRelativePaths.Select(RepoPath.Normalize), RepoPath.PathComparer);
    }

    [Description("Read a file with per-line content hashes for edit anchoring.")]
    public virtual string ReadFileWithHashes(
        [Description("File path relative to repo root")]
        string? path,
        [Description("1-based first line to read")]
        int startLine = 1,
        [Description("Maximum number of lines")]
        int? maxLines = null)
    {
        var rel = RepoPath.Normalize(path ?? string.Empty);
        var full = _Guard.Resolve(path, out _);
        if (full is null)
        {
            return $"access denied: {path}";
        }

        var (raw, hashes, error) = ReadRawLines(rel, full);
        if (error is not null)
        {
            return error;
        }

        var lines = raw ?? throw new InvalidOperationException("ReadRawLines returned no error but no lines");
        var lineHashes = hashes ?? throw new InvalidOperationException("ReadRawLines returned no error but no hashes");
        var start = Math.Max(1, startLine);
        var take = Math.Min(maxLines ?? MaxLines, MaxLines);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicated = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in lineHashes)
        {
            if (!seen.Add(h))
            {
                duplicated.Add(h);
            }
        }

        var sb = new StringBuilder();
        var emitted = 0;
        for (var i = start - 1; i < lines.Count && emitted < take; i++, emitted++)
        {
            var marker = duplicated.Contains(lineHashes[i]) ? "*" : string.Empty;
            sb.Append(i + 1).Append(' ').Append(lineHashes[i]).Append(marker).Append(": ")
                .AppendLine(HashLine.Normalize(lines[i]));
        }

        if (emitted == 0 && lines.Count < start)
        {
            return $"file has {lines.Count} lines; startLine {start} is out of range";
        }

        if (lines.Count > start - 1 + emitted)
        {
            sb.AppendLine($"…[{lines.Count - (start - 1 + emitted)} more lines]");
        }

        return sb.ToString();
    }

    [Description("Apply one or more line edits to a file. All edits must succeed or none are applied.")]
    public virtual string EditFile(
        [Description("File path relative to repo root")]
        string path,
        [Description("Line edits to apply atomically")]
        LineEdit[] edits)
    {
        if (!TryResolveWritable(path, out var rel, out var full, out var denyError))
        {
            return denyError!;
        }

        if (edits.Length == 0)
        {
            return "no edits provided";
        }

        var (raw, hashes, readError) = ReadRawLines(rel, full!);
        if (readError is not null)
        {
            return readError;
        }

        if (!EditFileSnapshots.TryCheckEditable(raw!, out var endingsError, out var newLine))
        {
            return endingsError!;
        }

        var content = raw!.Select(HashLine.Normalize).ToArray();
        var result = LineEditEngine.Apply(content, hashes!, edits, rel, out var newLines);
        if (!result.Success)
        {
            return result.Error!;
        }

        WriteAtomic(rel, full!, newLines, newLine!);
        _Sessions.Record(rel, result.Outcomes);
        _Snapshots.Invalidate(rel);
        return FormatApplied(rel, edits.Length, result.Outcomes, result.NewFileHash!);
    }

    /// <summary>Reads a file as normalized content lines (no terminators). Pipeline-facing.</summary>
    public virtual string[] ReadAllLines(string relativePath)
    {
        var rel = RepoPath.Normalize(relativePath);
        var full = _Guard.Resolve(rel, out _);
        if (full is null)
        {
            throw new InvalidOperationException($"access denied: {relativePath}");
        }

        if (!File.Exists(full))
        {
            throw new FileNotFoundException($"not found: {rel}", full);
        }

        if (!EnsureStablePath(rel, full, out var error))
        {
            throw new InvalidOperationException(error ?? $"access denied: {relativePath}");
        }

        return File.ReadAllLines(full).Select(HashLine.Normalize).ToArray();
    }

    /// <summary>
    /// Replaces <c>[startLine..endLine]</c> (1-based inclusive) with <paramref name="replacement"/>
    /// only when the current content hash of that range equals <paramref name="expectedRangeHash"/>
    /// (drift guard for pipeline-applied fixes). Records the session edit on success.
    /// </summary>
    public virtual EditResult ApplyRange(
        string relativePath, int startLine, int endLine, string replacement, string expectedRangeHash)
    {
        if (!TryResolveWritable(relativePath, out var rel, out var full, out var denyError))
        {
            return new EditResult(false, denyError ?? $"access denied: {relativePath}", [], null);
        }

        var (raw, hashes, readError) = ReadRawLines(rel, full!);
        if (readError is not null)
        {
            return new EditResult(false, readError, [], null);
        }

        if (!EditFileSnapshots.TryCheckEditable(raw!, out var endingsError, out var newLine))
        {
            return new EditResult(false, endingsError, [], null);
        }

        var content = raw!.Select(HashLine.Normalize).ToArray();
        if (startLine < 1 || endLine > content.Length || startLine > endLine)
        {
            return new EditResult(false, $"invalid line range {startLine}-{endLine}", [], null);
        }

        var current = HashLine.Of(string.Join('\n', content.Skip(startLine - 1).Take(endLine - startLine + 1)));
        if (!string.Equals(current, expectedRangeHash, StringComparison.Ordinal))
        {
            return new EditResult(
                false,
                $"hash mismatch at {rel}:{startLine}-{endLine} — re-read and retry",
                [],
                null);
        }

        var edit = new LineEdit(null, null, startLine, endLine, replacement);
        var result = LineEditEngine.Apply(content, hashes!, [edit], rel, out var newLines);
        if (!result.Success)
        {
            return result;
        }

        WriteAtomic(rel, full!, newLines, newLine!);
        _Sessions.Record(rel, result.Outcomes);
        _Snapshots.Invalidate(rel);
        return result;
    }

    /// <summary>
    /// Writes content lines using the original raw snapshot when they restore the
    /// session's original content; otherwise the dominant line ending is used.
    /// Writes outside the writable set fail.
    /// </summary>
    public virtual void WriteAllLines(string relativePath, string[] lines)
    {
        if (!TryResolveWritable(relativePath, out var rel, out var full, out var denyError))
        {
            throw new InvalidOperationException(denyError ?? $"access denied: {relativePath}");
        }

        if (_Snapshots.TryGetOriginalBytes(rel, lines, out var original))
        {
            WriteAtomic(rel, full!, original);
            return;
        }

        var cached = _Snapshots.CachedRaw(rel);
        var newLine = "\n";
        if (cached is {Length: > 0})
        {
            newLine = HashLine.DetectNewLine(cached);
        }
        else if (File.Exists(full))
        {
            var (raw, _, _) = ReadRawLines(rel, full);
            if (raw is {Count: > 0})
            {
                newLine = HashLine.DetectNewLine(raw);
            }
        }

        WriteAtomic(rel, full!, string.Join(newLine, lines) + newLine);
    }

    /// <summary>Restores the exact bytes first observed by this edit session. Used by the
    /// pipeline when an edit pass is declined or host verification fails; never exposed as an
    /// agent tool.</summary>
    public virtual void RevertFile(string relativePath)
    {
        var rel = RepoPath.Normalize(relativePath);
        if (!TryResolveWritable(relativePath, out _, out var full, out var error))
            throw new InvalidOperationException(error ?? $"access denied: {relativePath}");
        if (!_Snapshots.TryGetOriginal(rel, out var original))
            throw new InvalidOperationException($"no original snapshot is available for {rel}");
        WriteAtomic(rel, full!, original);
        _Sessions.Remove(rel);
        _Snapshots.Invalidate(rel);
    }

    /// <summary>The merged change this editor session produced on a file: the contiguous
    /// region from the first to the last edited line, with its CURRENT content as
    /// Replacement. Null when the session made no edits to the file.</summary>
    public virtual (int StartLine, int EndLine, string Replacement)? GetSessionChange(string relativePath)
    {
        var rel = RepoPath.Normalize(relativePath);
        var range = _Sessions.GetRange(rel);
        if (range is null)
        {
            return null;
        }

        var full = _Guard.Resolve(rel, out _);
        if (full is null || !File.Exists(full) || !EnsureStablePath(rel, full, out _))
        {
            return null;
        }

        var (raw, _, error) = ReadRawLines(rel, full);
        if (error is not null)
        {
            return null;
        }

        var current = raw!.Select(HashLine.Normalize).ToArray();
        var length = range.EndLine >= range.StartLine
            ? range.EndLine - range.StartLine + 1
            : 0;
        var replacement = string.Join('\n', current.Skip(Math.Max(0, range.StartLine - 1)).Take(length));
        return (range.StartLine, range.EndLine, replacement);
    }

    private bool TryResolveWritable(string? path, out string rel, out string? full, out string? error)
    {
        rel = RepoPath.Normalize(path ?? string.Empty);
        full = _Guard.Resolve(rel, out error);
        if (full is null)
        {
            error = $"access denied: {path}";
            return false;
        }

        if (!_Writable.Contains(rel))
        {
            error = $"access denied: {path} is outside the writable set";
            full = null;
            return false;
        }

        if (!File.Exists(full))
        {
            error = $"not found: {path}";
            return false;
        }

        if (!EnsureStablePath(rel, full, out error))
        {
            return false;
        }

        return true;
    }

    /// <summary>Reads raw lines WITH their terminators; binary/unreadable/missing refusal
    /// parity with RepoReadTools.ReadFile. Caches the raw lines (for byte-exact reverts)
    /// together with their per-line hashes, computed once per content change and reused by
    /// <see cref="ReadFileWithHashes"/> and edit resolution. Cache validity is byte-exact:
    /// a fresh read whose bytes equal the snapshot reuses it; anything else recomputes.</summary>
    private (IReadOnlyList<string>? Lines, string[]? Hashes, string? Error) ReadRawLines(string rel, string full)
    {
        if (!File.Exists(full))
        {
            return (null, null, $"not found: {rel}");
        }

        if (!EnsureStablePath(rel, full, out var pathError))
        {
            return (null, null, pathError);
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(full);
        }
        catch (IOException)
        {
            return (null, null, $"unreadable: {rel}");
        }
        catch (UnauthorizedAccessException)
        {
            return (null, null, $"unreadable: {rel}");
        }

        return _Snapshots.Observe(rel, bytes, HashFunction);
    }

    private void WriteAtomic(string rel, string full, string[] lines, string newLine)
        => WriteAtomic(rel, full, string.Join(newLine, lines) + newLine);

    // File.Move(temp, full, overwrite: true) atomically replaces the destination entry,
    // rather than following a destination symlink. Stable-path checks still have a residual
    // race window between validation and replacement.
    private void WriteAtomic(string rel, string full, string text)
    {
        if (!EnsureStablePath(rel, full, out var error))
        {
            throw new IOException(error);
        }

        var dir = Path.GetDirectoryName(full)!;
        // KeyedLockPool serializes writers for a checkout; deterministic sibling names are safe.
        var temp = Path.Combine(dir, "." + Path.GetFileName(full) + ".rf-edit.tmp");
        TryDeleteStale(temp);
        try
        {
            File.WriteAllText(temp, text);
            if (!EnsureStablePath(rel, full, out error))
            {
                throw new IOException(error);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            TryDeleteStale(temp);
        }
    }

    private void WriteAtomic(string rel, string full, byte[] bytes)
    {
        if (!EnsureStablePath(rel, full, out var error))
        {
            throw new IOException(error);
        }

        var dir = Path.GetDirectoryName(full)!;
        // KeyedLockPool serializes writers for a checkout; deterministic sibling names are safe.
        var temp = Path.Combine(dir, "." + Path.GetFileName(full) + ".rf-revert.tmp");
        TryDeleteStale(temp);
        try
        {
            File.WriteAllBytes(temp, bytes);
            if (!EnsureStablePath(rel, full, out error))
            {
                throw new IOException(error);
            }

            File.Move(temp, full, overwrite: true);
        }
        finally
        {
            TryDeleteStale(temp);
        }
    }

    private static void TryDeleteStale(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }


    private bool EnsureStablePath(string rel, string full, out string? error)
    {
        error = null;
        try
        {
            var attributes = File.GetAttributes(full);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                error = $"access denied: {rel}";
                return false;
            }
        }
        catch (FileNotFoundException)
        {
            error = $"not found: {rel}";
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            error = $"not found: {rel}";
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"unreadable: {rel}";
            return false;
        }

        var resolved = _Guard.Resolve(rel, out _);
        if (resolved is null ||
            !string.Equals(Path.GetFullPath(resolved), Path.GetFullPath(full), StringComparison.Ordinal))
        {
            error = $"access denied: {rel}";
            return false;
        }

        return true;
    }

    private static string FormatApplied(
        string rel, int editCount, IReadOnlyList<EditOutcome> outcomes, string newFileHash)
    {
        var sb = new StringBuilder();
        sb.Append("applied ").Append(editCount).Append(" edits to ").AppendLine(rel);
        foreach (var o in outcomes)
        {
            var original = o.ToLine - o.FromLine + 1;
            var range = o.FromLine == o.ToLine ? $"lines {o.FromLine}" : $"lines {o.FromLine}-{o.ToLine}";
            if (o.ReplacementLineCount == 0)
            {
                sb.Append("  - ").Append(range).AppendLine(" → deleted");
            }
            else
            {
                var net = o.ReplacementLineCount - original;
                sb.Append("  - ").Append(range).Append(" → ").Append(o.ReplacementLineCount)
                    .Append(" line").Append(o.ReplacementLineCount == 1 ? string.Empty : "s")
                    .Append(" (").Append(net.ToString("+0;-0;0")).AppendLine(" net)");
            }
        }

        sb.Append("new file hash: ").Append(newFileHash).AppendLine("  (call read_file_with_hashes to verify)");
        return sb.ToString();
    }
}

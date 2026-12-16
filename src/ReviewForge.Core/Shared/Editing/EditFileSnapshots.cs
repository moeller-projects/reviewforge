using System.Text;
using ReviewForge.Core.Analysis;

namespace ReviewForge.Core.Editing;

/// <summary>Session-local original bytes and byte-exact line/hash cache. No filesystem access.</summary>
internal sealed class EditFileSnapshots
{
    private readonly Dictionary<string, FileSnapshot> _Cache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _Originals = new(StringComparer.Ordinal);

    internal (IReadOnlyList<string>? Lines, string[]? Hashes, string? Error) Observe(
        string path, byte[] bytes, Func<string, string> hash)
    {
        // Originals precede binary refusal and cache acquisition, including refused reads.
        _Originals.TryAdd(path, bytes);
        var scanLength = Math.Min(bytes.Length, 8192);
        for (var i = 0; i < scanLength; i++)
        {
            if (bytes[i] == 0)
                return (null, null, "refused: binary file");
        }

        if (_Cache.TryGetValue(path, out var snapshot) && snapshot.Bytes.AsSpan().SequenceEqual(bytes))
            return (snapshot.Raw, snapshot.Hashes, null);

        var lines = SplitKeepEndings(Encoding.UTF8.GetString(bytes));
        var hashes = lines.Select(hash).ToArray();
        _Cache[path] = new FileSnapshot(bytes, lines, hashes);
        return (lines, hashes, null);
    }

    internal void Invalidate(string path) => _Cache.Remove(path);

    internal string[]? CachedRaw(string path) => _Cache.TryGetValue(path, out var snapshot) ? snapshot.Raw : null;

    internal bool TryGetOriginal(string path, out byte[] bytes) => _Originals.TryGetValue(path, out bytes!);

    internal bool TryGetOriginalBytes(string path, IReadOnlyList<string> lines, out byte[] bytes)
    {
        bytes = [];
        if (!_Originals.TryGetValue(path, out var original))
            return false;

        var originalLines = SplitKeepEndings(Encoding.UTF8.GetString(original));
        if (originalLines.Length != lines.Count ||
            originalLines.Where((line, index) =>
                !string.Equals(HashLine.Normalize(line), lines[index], StringComparison.Ordinal)).Any())
            return false;

        bytes = original;
        return true;
    }

    /// <summary>Editable only when one ending family holds >90% of terminated lines.</summary>
    internal static bool TryCheckEditable(IReadOnlyList<string> rawLines, out string? error, out string? newLine)
    {
        error = null;
        var crlf = 0;
        var lf = 0;
        foreach (var l in rawLines)
        {
            if (l.EndsWith("\r\n", StringComparison.Ordinal))
                crlf++;
            else if (l.EndsWith("\n", StringComparison.Ordinal))
                lf++;
        }

        var terminated = crlf + lf;
        if (terminated > 0 && !(lf > terminated * 0.9) && !(crlf > terminated * 0.9))
        {
            error = "refused: mixed line endings";
            newLine = null;
            return false;
        }

        newLine = crlf > lf ? "\r\n" : "\n";
        return true;
    }

    private static string[] SplitKeepEndings(string text)
    {
        var lines = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                lines.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        }

        if (start < text.Length)
            lines.Add(text[start..]);

        return [.. lines];
    }

    private sealed record FileSnapshot(byte[] Bytes, string[] Raw, string[] Hashes);
}

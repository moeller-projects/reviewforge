using System.Text;

namespace ReviewForge.Core.Ports;

public enum GitTreeEntryKind { File, Directory, Symlink, Submodule }

/// <summary>UTF-8 prefix; binary blobs have empty text. LineCount counts returned text lines.</summary>
public sealed record GitBlobRead(string Text, bool IsBinary, bool Truncated, int LineCount)
{
    public static GitBlobRead FromBytes(ReadOnlySpan<byte> bytes, long maxBytes, long? fullSize = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var truncated = (fullSize ?? bytes.Length) > maxBytes;
        if (bytes[..Math.Min(bytes.Length, 8192)].Contains((byte)0))
            return new("", true, truncated, 0);
        var text = Encoding.UTF8.GetString(bytes[..(int)Math.Min(bytes.Length, maxBytes)]);
        using var reader = new StringReader(text);
        var lines = 0;
        while (reader.ReadLine() is not null) lines++;
        return new(text, false, truncated, lines);
    }
}

/// <summary>Immediate child with a repository-relative path. Size is present only for regular files.</summary>
public sealed record GitTreeEntry(string Path, GitTreeEntryKind Kind, long? Size);

public sealed record GitGrepBudget(int MaxMatches = 200, long MaxFileBytes = 1_048_576,
    long MaxTotalLines = 200_000, int WallTimeMs = 10_000);
public sealed record GitTreeGrepHit(string Path, int Line, string Text);
public sealed record GitTreeGrepResult(IReadOnlyList<GitTreeGrepHit> Hits, bool Truncated,
    string? TruncationReason, string? Error = null);

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Infrastructure.Filesystem;

/// <summary>Private local diagnostic artifacts. The directory must be dedicated and single-Service-owned.</summary>
/// <remarks>Windows permissions inherit the operator-restricted parent ACL. Filesystem operations cannot
/// defeat a malicious concurrent directory owner; shared untrusted writable directories are unsupported.</remarks>
public sealed class FileAgentTraceWriter : IAgentTraceWriter
{
    private const int MaxEntries = 10000;
    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode FileModeBits = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly JsonSerializerOptions ReadOptions = new(JsonOptions) { RespectRequiredConstructorParameters = true };
    private readonly string _Directory;
    private readonly long _MaxPassBytes;
    private readonly long _MaxTotalBytes;
    private readonly int _RetentionDays;
    private readonly TimeProvider _Clock;
    private readonly SemaphoreSlim _Gate = new(1, 1);
    private readonly Func<string, byte[], CancellationToken, Task> _WriteFile = WritePrivateAsync;
    private readonly Action<string, string> _PublishFile = (source, target) => File.Move(source, target, overwrite: false);

    public FileAgentTraceWriter(string directory, long maxPassBytes = 8 * 1024 * 1024,
        long maxTotalBytes = 256 * 1024 * 1024, int retentionDays = 3, TimeProvider? timeProvider = null)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            throw new ArgumentException("A dedicated absolute trace directory is required.", nameof(directory));
        _Directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (_Directory == Path.GetPathRoot(_Directory))
            throw new ArgumentException("A filesystem root is not a dedicated trace directory.", nameof(directory));
        if (maxPassBytes <= 0 || maxPassBytes > 64L * 1024 * 1024 || maxTotalBytes < maxPassBytes ||
            maxTotalBytes > 10L * 1024 * 1024 * 1024 || retentionDays is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(maxPassBytes), "Invalid trace storage limits.");
        _MaxPassBytes = maxPassBytes;
        _MaxTotalBytes = maxTotalBytes;
        _RetentionDays = retentionDays;
        _Clock = timeProvider ?? TimeProvider.System;
    }

    // Narrow test seams for disk-full and mid-publication failures that real filesystems cannot reproduce portably.
    internal FileAgentTraceWriter(string directory, Func<string, byte[], CancellationToken, Task>? writeFile,
        Action<string, string>? publishFile) : this(directory)
    {
        if (writeFile is not null) _WriteFile = writeFile;
        if (publishFile is not null) _PublishFile = publishFile;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await _Gate.WaitAsync(cancellationToken);
        try
        {
            CreatePrivateDirectory(_Directory);
            Admit(Scan(cleanTemps: true, cancellationToken), 0, cancellationToken);
            var probe = Path.Combine(_Directory, $".{Guid.NewGuid():N}.{Guid.NewGuid():N}.tmp");
            try { await _WriteFile(probe, [], cancellationToken); }
            finally { DeleteChecked(probe); }
        }
        finally { _Gate.Release(); }
    }

    public async Task WriteAsync(AgentTrace trace, CancellationToken cancellationToken)
    {
        await _Gate.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            CreatePrivateDirectory(_Directory);
            var run = Path.Combine(_Directory, trace.RunId.ToString("N"));
            var jsonPath = Path.Combine(run, trace.PassId.ToString("N") + ".json");
            var markdownPath = Path.ChangeExtension(jsonPath, ".md");
            // Check before retention: even an expired duplicate must never be replaced.
            EnsureAbsent(jsonPath);
            EnsureAbsent(markdownPath);
            var (json, markdown) = Encode(trace, cancellationToken);
            Admit(Scan(cleanTemps: false, cancellationToken), (long)json.Length + markdown.Length, cancellationToken);
            CreatePrivateDirectory(run);
            var jsonTemp = Path.Combine(run, $".{trace.PassId:N}.{Guid.NewGuid():N}.tmp");
            var markdownTemp = Path.Combine(run, $".{trace.PassId:N}.{Guid.NewGuid():N}.tmp");
            try
            {
                await _WriteFile(jsonTemp, json, cancellationToken);
                await _WriteFile(markdownTemp, markdown, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                EnsureAbsent(jsonPath);
                _PublishFile(jsonTemp, jsonPath);
                EnsureAbsent(markdownPath);
                _PublishFile(markdownTemp, markdownPath);
            }
            finally
            {
                DeleteChecked(jsonTemp);
                DeleteChecked(markdownTemp);
            }
        }
        finally { _Gate.Release(); }
    }

    /// <summary>Explicit, read-only lookup in one generated run directory; never returns host paths or raw JSON.</summary>
    public async Task<AgentTrace?> ReadLatestAsync(Guid runId, AgentTraceStage stage, RunKind kind, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var token = deadline.Token;
        await _Gate.WaitAsync(token);
        try
        {
            var run = Path.Combine(_Directory, runId.ToString("N"));
            CheckPath(run);
            if (!Directory.Exists(run)) return null;
            var watch = Stopwatch.StartNew();
            var entries = 0;
            long bytes = 0;
            AgentTrace? latest = null;
            // shortcut: exceptionally large runs refuse lookup; add indexed pass discovery if operators hit these budgets.
            foreach (var path in Directory.EnumerateFileSystemEntries(run))
            {
                CheckBudget(watch, token);
                if (++entries > 512) throw new IOException("Trace read entry budget exceeded.");
                CheckPath(path);
                if (Path.GetExtension(path) != ".json" || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var passId)
                    || (File.GetAttributes(path) & FileAttributes.Directory) != 0) continue;
                if (File.GetLastWriteTimeUtc(path) < _Clock.GetUtcNow().UtcDateTime.AddDays(-_RetentionDays)) continue;
                await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                    4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length > 8 * 1024 * 1024 || (bytes += stream.Length) > 32 * 1024 * 1024)
                    throw new IOException("Trace read byte budget exceeded.");
                var content = new byte[checked((int)stream.Length)];
                await stream.ReadExactlyAsync(content, token);
                AgentTrace? candidate;
                try
                {
                    using var json = JsonDocument.Parse(content);
                    if (json.RootElement.ValueKind != JsonValueKind.Object
                        || !json.RootElement.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number
                        || !version.TryGetInt32(out var schema) || schema != 1
                        || !json.RootElement.TryGetProperty("historyCoverage", out var coverage)
                        || coverage.ValueKind != JsonValueKind.String || coverage.GetString() != "retained-session-history") continue;
                    candidate = json.RootElement.Deserialize<AgentTrace>(ReadOptions);
                }
                catch (JsonException) { continue; }
                if (candidate is null || !ValidExport(candidate) || candidate.RunId != runId || candidate.PassId != passId
                    || candidate.Stage != stage.ToString() || candidate.RunKind != kind.ToString()) continue;
                if (latest is null || candidate.StartedAtUtc > latest.StartedAtUtc
                    || candidate.StartedAtUtc == latest.StartedAtUtc && (candidate.EndedAtUtc > latest.EndedAtUtc
                        || candidate.EndedAtUtc == latest.EndedAtUtc && string.CompareOrdinal(candidate.PassId.ToString("N"), latest.PassId.ToString("N")) > 0))
                    latest = candidate;
            }
            CheckBudget(watch, token);
            return latest;
        }
        finally { _Gate.Release(); }
    }

    private static bool ValidExport(AgentTrace trace)
    {
        if (trace.Profile is null || trace.Profile.Length > 128
            || trace.StartedAtUtc == default || trace.EndedAtUtc < trace.StartedAtUtc
            || trace.Outcome is not ("returned" or "failed" or "cancelled") || trace.OmittedContentCount < 0
            || trace.Messages is null || trace.Messages.Count > 256) return false;
        var count = 0;
        foreach (var message in trace.Messages)
        {
            if (message is null || message.Role is not ("system" or "user" or "assistant" or "tool" or "unsupported")
                || message.Contents is null || (count += message.Contents.Count) > 1024) return false;
            foreach (var part in message.Contents)
                if (part is null || part.Kind is not ("text" or "reasoning-summary" or "tool-call" or "tool-result" or "unsupported")
                    || part.Text is null || part.Text.Length > 1024 * 1024 || part.CallId?.Length > 16400 || part.Name?.Length > 16400) return false;
        }
        return true;
    }

    private (byte[] Json, byte[] Markdown) Encode(AgentTrace trace, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        if (trace.Messages.Count > 4096 || trace.RunKind.Length > 1024 || trace.Stage.Length > 1024 ||
            trace.Profile.Length > 1024 || trace.Outcome.Length > 1024 || trace.OmittedContentCount < 0)
            throw new IOException("Trace projection exceeds traversal limits.");
        var parts = new List<(int Message, AgentTraceContent Content)>();
        var count = 0;
        long characters = 0;
        var accepting = true;
        for (var i = 0; i < trace.Messages.Count; i++)
        {
            CheckBudget(watch, token);
            var message = trace.Messages[i];
            if (message.Role.Length > 1024 || message.Contents.Count > 16384 - count)
                throw new IOException("Trace projection exceeds traversal limits.");
            count += message.Contents.Count;
            foreach (var part in message.Contents)
            {
                var length = (long)part.Text.Length + part.Kind.Length + (part.CallId?.Length ?? 0) + (part.Name?.Length ?? 0);
                characters += length;
                accepting &= length <= 1024 * 1024 && characters <= 8 * 1024 * 1024;
                if (accepting) parts.Add((i, part));
            }
        }

        (byte[] Json, byte[] Markdown) Render(int take)
        {
            CheckBudget(watch, token);
            var messages = parts.Take(take).GroupBy(p => p.Message)
                .Select(g => new AgentTraceMessage(trace.Messages[g.Key].Role, g.Select(p => p.Content).ToArray())).ToArray();
            var projected = trace with
            {
                Messages = messages,
                Truncated = trace.Truncated || take < count,
                OmittedContentCount = checked(trace.OmittedContentCount + count - take)
            };
            var result = (JsonSerializer.SerializeToUtf8Bytes(projected, JsonOptions),
                Encoding.UTF8.GetBytes(RenderMarkdown(projected)));
            CheckBudget(watch, token);
            return result;
        }

        var best = Render(0);
        if ((long)best.Json.Length + best.Markdown.Length > _MaxPassBytes)
            throw new IOException("Trace metadata exceeds pass budget.");
        var low = 0;
        var high = parts.Count;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            var candidate = Render(middle);
            if ((long)candidate.Json.Length + candidate.Markdown.Length <= _MaxPassBytes)
            {
                low = middle;
                best = candidate;
            }
            else high = middle - 1;
        }
        return best;
    }

    private static string RenderMarkdown(AgentTrace trace)
    {
        var builder = new StringBuilder("# Agent trace\n\n" +
            "Coverage: archival retained session history, not exact requests.\n" +
            "No hidden chain-of-thought; readable reasoning is a provider-exposed summary only.\n" +
            "System instructions are not included. Synthetic text is not proof of physical provider calls.\n" +
            "Unmatched calls have result unavailable. Files remain sensitive; this is not a resumable session.\n\n");
        Block(JsonSerializer.Serialize(trace with { Messages = [] }, JsonOptions));
        var results = trace.Messages.SelectMany(m => m.Contents).Where(p => p.Kind == "tool-result")
            .Select(p => p.CallId).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var message in trace.Messages)
        {
            builder.Append("## Message\n\n");
            Block(message.Role);
            foreach (var content in message.Contents)
            {
                builder.Append("### Content\n\n");
                Block($"Kind: {content.Kind}\nCall ID: {content.CallId}\nTool name: {content.Name}\n\n{content.Text}");
                if (content.Kind == "tool-call" && (content.CallId is null || !results.Contains(content.CallId)))
                    builder.Append("Result unavailable.\n\n");
            }
        }
        return builder.ToString();

        void Block(string text)
        {
            // Encode HTML even inside fences: downstream Markdown viewers need no raw HTML support.
            text = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal);
            var longest = 0;
            var current = 0;
            foreach (var character in text)
            {
                current = character == '`' ? current + 1 : 0;
                longest = Math.Max(longest, current);
            }
            var fence = new string('`', Math.Max(3, longest + 1));
            builder.Append(fence).Append('\n').Append(text).Append('\n').Append(fence).Append("\n\n");
        }
    }

    private sealed record Entry(string Path, long Bytes, DateTime Modified, string? PairKey, string Extension);

    private List<Entry> Scan(bool cleanTemps, CancellationToken token)
    {
        CheckPath(_Directory);
        var entries = new List<Entry>();
        var runDirectories = new List<string>();
        var scanned = 0;
        var watch = Stopwatch.StartNew();
        var now = _Clock.GetUtcNow().UtcDateTime;
        foreach (var path in Directory.EnumerateFileSystemEntries(_Directory))
        {
            Visit(path);
            if ((File.GetAttributes(path) & FileAttributes.Directory) != 0)
            {
                if (!GeneratedId(Path.GetFileName(path))) throw new IOException("Unknown trace directory.");
                runDirectories.Add(path);
                foreach (var child in Directory.EnumerateFileSystemEntries(path))
                {
                    Visit(child);
                    if ((File.GetAttributes(child) & FileAttributes.Directory) != 0)
                        throw new IOException("Nested trace directory.");
                    Add(child, generatedRun: true);
                }
            }
            else Add(path, generatedRun: false);
        }
        // Validate the entire bounded scan before deleting anything.
        foreach (var entry in entries.ToArray())
        {
            CheckBudget(watch, token);
            var staleTemp = cleanTemps && IsTemp(Path.GetFileName(entry.Path)) && entry.Modified < now.AddHours(-1);
            var expired = entry.PairKey is not null && entry.Modified < now.AddDays(-_RetentionDays);
            if (staleTemp || expired)
            {
                DeleteChecked(entry.Path);
                entries.Remove(entry);
            }
        }
        foreach (var directory in runDirectories)
        {
            CheckBudget(watch, token);
            DeleteEmptyDirectory(directory);
        }
        return entries;

        void Visit(string path)
        {
            CheckBudget(watch, token);
            if (++scanned > MaxEntries)
                throw new IOException("Trace directory scan budget exceeded.");
            CheckPath(path);
        }

        void Add(string path, bool generatedRun)
        {
            var info = new FileInfo(path);
            var extension = info.Extension;
            var owned = generatedRun && (extension is ".json" or ".md") && GeneratedId(Path.GetFileNameWithoutExtension(path));
            entries.Add(new(path, info.Length, info.LastWriteTimeUtc,
                owned ? Path.Combine(info.DirectoryName!, Path.GetFileNameWithoutExtension(path)) : null, extension));
        }
    }

    private void Admit(List<Entry> entries, long incoming, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        var total = entries.Sum(e => e.Bytes);
        foreach (var pair in entries.Where(e => e.PairKey is not null).GroupBy(e => e.PairKey)
                     .Where(g => g.Count() == 2 && g.Any(e => e.Extension == ".json") && g.Any(e => e.Extension == ".md"))
                     .OrderBy(g => g.Max(e => e.Modified)))
        {
            CheckBudget(watch, token);
            if (total <= _MaxTotalBytes - incoming) break;
            foreach (var entry in pair)
            {
                CheckBudget(watch, token);
                DeleteChecked(entry.Path);
                total -= entry.Bytes;
            }
            DeleteEmptyDirectory(Path.GetDirectoryName(pair.First().Path)!);
        }
        if (total > _MaxTotalBytes - incoming) throw new IOException("Trace directory budget unavailable.");
    }

    private static void CheckBudget(Stopwatch watch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (watch.Elapsed > TimeSpan.FromSeconds(2)) throw new IOException("Trace work time budget exceeded.");
    }

    private static bool GeneratedId(string value) => value.Length == 32 && Guid.TryParseExact(value, "N", out _);

    private static bool IsTemp(string name)
    {
        var parts = name.Split('.');
        return parts.Length == 4 && parts[0].Length == 0 && GeneratedId(parts[1]) && GeneratedId(parts[2]) && parts[3] == "tmp";
    }

    private static void CheckPath(string path)
    {
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Linked trace paths are not supported.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void EnsureAbsent(string path)
    {
        CheckPath(path);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { return; }
        catch (DirectoryNotFoundException) { return; }
        throw new IOException("Trace destination already exists.");
    }

    private static void CreatePrivateDirectory(string path)
    {
        CheckPath(path);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else
        {
            Directory.CreateDirectory(path, DirectoryMode);
            CheckPath(path);
            File.SetUnixFileMode(path, DirectoryMode);
        }
        CheckPath(path);
    }

    private static async Task WritePrivateAsync(string path, byte[] bytes, CancellationToken token)
    {
        EnsureAbsent(path);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = FileModeBits;
        await using var stream = new FileStream(path, options);
        await stream.WriteAsync(bytes, token);
        await stream.FlushAsync(token);
    }

    private static void DeleteEmptyDirectory(string path)
    {
        CheckPath(path);
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    private static void DeleteChecked(string path)
    {
        CheckPath(path);
        File.Delete(path);
    }
}

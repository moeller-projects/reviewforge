using System.Text.Json;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Infrastructure.Search;

/// <summary>Parses bounded candidate locations, not trusted evidence.</summary>
/// <remarks>
/// Deliberately uses rg --json instead of colon-delimited output: absolute Windows paths,
/// colon-containing names and newline-containing names otherwise have ambiguous boundaries.
/// JSON mode does not enforce max-columns; full candidate lines are retained within the
/// process output cap for exact pinned-line verification. Tools cap display previews.
/// Non-UTF8 (base64-only) paths are omitted rather than decoded into ambiguous names.
/// </remarks>
internal static class RipgrepJsonParser
{
    private const int MaxOutputChars = 65536;

    public static OrgSearchResult Parse(string output, IReadOnlyDictionary<string, string> roots, int maxHits)
    {
        List<OrgSearchHit> hits = [];
        var truncated = output.Length > MaxOutputChars;
        var end = Math.Min(output.Length, MaxOutputChars);
        var guard = new RepoPathGuard(Path.GetFullPath("."));
        var start = 0;
        while (start < end)
        {
            var newline = output.IndexOf('\n', start, end - start);
            if (newline < 0) { truncated = true; break; }
            var record = output.AsMemory(start, newline - start);
            start = newline + 1;
            if (record.Span.Trim().IsEmpty) continue;
            try
            {
                using var document = JsonDocument.Parse(record);
                var message = document.RootElement;
                if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("type", out var type) || type.GetString() != "match") continue;
                if (!message.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                    !data.TryGetProperty("path", out var path) || !TryText(path, out var fullPath) ||
                    !data.TryGetProperty("lines", out var lines) || !TryText(lines, out var text) ||
                    !data.TryGetProperty("line_number", out var number) || !number.TryGetInt32(out var line) || line <= 0) continue;

                foreach (var (repositoryId, root) in roots)
                {
                    var normalizedRoot = root.Replace('\\', '/').TrimEnd('/') + "/";
                    var normalizedPath = fullPath.Replace('\\', '/');
                    var windowsRoot = normalizedRoot.StartsWith("//", StringComparison.Ordinal) || normalizedRoot.Length > 1 && normalizedRoot[1] == ':';
                    var comparison = windowsRoot ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!normalizedPath.StartsWith(normalizedRoot, comparison)) continue;
                    var relative = normalizedPath[normalizedRoot.Length..];
                    if (relative.Length == 0 || relative.Split('/').Any(s => s is ".." or "." or "") || guard.IsDenied(relative)) break;
                    var preview = text.TrimEnd('\r', '\n');
                    hits.Add(new(repositoryId, relative, line, preview));
                    // A saturated result is conservatively incomplete even if exactly at the cap.
                    if (hits.Count >= maxHits) return new(hits, true, null);
                    break;
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                return new([], truncated, "Organization search returned invalid JSON output.");
            }
        }
        return new(hits, truncated, null);
    }

    private static bool TryText(JsonElement value, out string text)
    {
        text = "";
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("text", out var property) || property.ValueKind != JsonValueKind.String) return false;
        text = property.GetString()!;
        return true;
    }
}

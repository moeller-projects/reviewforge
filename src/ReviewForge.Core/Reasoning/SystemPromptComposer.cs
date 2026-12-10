using System.Collections.Concurrent;
using System.Globalization;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>
/// Loads embedded or configured review and fix-pass prompts and appends the active pack
/// manifest. Compositions are memoized so the shared prefix (system prompt +
/// pack manifest) is byte-identical across runs, letting provider-side prompt caching
/// hit on every request. The cache key includes the override file's last-write timestamp,
/// so editing an override takes effect without a restart; the embedded path never stats
/// the disk.
/// </summary>
public static class SystemPromptComposer
{
    private static readonly ITextTemplateRenderer Templates = ScribanTextTemplateRenderer.Default;

    // Keyed by composition kind + source + rulebook version hash + override mtime. The
    // kind prefix separates review and fix-pass compositions of the same file.
    private static readonly ConcurrentDictionary<string, Lazy<string>> Cache = new(StringComparer.Ordinal);

    // Repeated override edits or rulebook churn would otherwise grow the process-wide
    // cache forever; clearing is safe because memoization is an optimization — entries
    // re-compose on demand.
    private const int CacheCap = 64;

    public static string Compose(string? overridePath = null, RuleBook? ruleBook = null, bool hasOrgContext = false)
        => Memoized(hasOrgContext ? "review-org" : "review", overridePath, ruleBook?.VersionHash, () => ComposeCore(overridePath, ruleBook, hasOrgContext));

    /// <summary>Composes the embedded read-only resolve-comment triage prompt.</summary>
    public static string ComposeTriage()
        => Memoized("triage", overridePath: null, versionHash: null, () => Templates.Render("Prompts/resolve-triage-system"));

    public static string ComposeFixPass(string? overridePath = null)
        => Memoized("fixpass", overridePath, versionHash: null, () => ComposeFixPassCore(overridePath));

    private static string Memoized(string kind, string? overridePath, string? versionHash, Func<string> compose)
    {
        var key = CacheKey(kind, overridePath, versionHash);
        var lazy = Cache.GetOrAdd(
            key,
            _ => new Lazy<string>(compose, LazyThreadSafetyMode.ExecutionAndPublication));
        if (Cache.Count > CacheCap)
        {
            Cache.Clear();
        }
        try
        {
            return lazy.Value;
        }
        catch
        {
            // A faulting composition (e.g. override file deleted between the key stat and
            // the read) must not poison the cache: evict only if this exact lazy still
            // owns the slot so a racing success is not discarded, then let the next call
            // retry.
            Cache.TryRemove(new KeyValuePair<string, Lazy<string>>(key, lazy));
            throw;
        }
    }

    private static string CacheKey(string kind, string? overridePath, string? versionHash)
    {
        string source;
        string stamp;
        if (string.IsNullOrWhiteSpace(overridePath))
        {
            source = "<embedded>";
            stamp = "-";
        }
        else
        {
            source = overridePath;
            stamp = File.GetLastWriteTimeUtc(overridePath).Ticks.ToString(CultureInfo.InvariantCulture);
        }

        return string.Concat(kind, "|", source, "|", versionHash ?? "-", "|", stamp);
    }

    private static string ComposeCore(string? overridePath, RuleBook? ruleBook, bool hasOrgContext)
    {
        var guidance = hasOrgContext ? Templates.Render("Prompts/org-context-guidance") : string.Empty;
        var prompt = !string.IsNullOrWhiteSpace(overridePath)
            ? File.ReadAllText(overridePath) + (hasOrgContext ? "\n\n" + guidance : string.Empty)
            : Templates.Render("Prompts/review-system", new { HasOrgContext = hasOrgContext, OrgContextGuidance = guidance });
        if (ruleBook is null) return prompt;
        return Templates.Render("Prompts/review-system-with-rules", new
        {
            Prompt = prompt.TrimEnd(),
            Nl = Environment.NewLine,
            Packs = ruleBook.Packs.Select(pack => new { pack.Id, pack.Version }).ToArray(),
        });
    }

    private static string ComposeFixPassCore(string? overridePath)
        => !string.IsNullOrWhiteSpace(overridePath)
            ? File.ReadAllText(overridePath)
            : Templates.Render("Prompts/fix-system");
}

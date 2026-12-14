using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Reasoning.Rules;

[ExcludeFromCodeCoverage]
public sealed record RulePack(string Id, string Title, int Version, RuleActivation Activation, IReadOnlyList<Rule> Rules);

[ExcludeFromCodeCoverage]
public sealed record Rule(string Id, string Title, string Description, string Category, string DefaultSeverity, bool Enabled);

[ExcludeFromCodeCoverage]
public sealed record RuleActivation(bool Always, IReadOnlyList<string> Extensions, IReadOnlyList<string> PathPatterns, IReadOnlyList<string> RootFiles);

public sealed class RuleBook
{
    public RuleBook(IReadOnlyList<RulePack> packs)
    {
        Packs = packs;
        Rules = packs.SelectMany(p => p.Rules).Where(r => r.Enabled)
            .ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
        VersionHash = ComputeVersionHash(packs);
    }

    public IReadOnlyList<RulePack> Packs { get; }
    public IReadOnlyDictionary<string, Rule> Rules { get; }
    public string VersionHash { get; }

    public bool TryGetRule(string id, out Rule rule) => Rules.TryGetValue(id, out rule!);

    /// <summary>
    /// Rulebook identity used for provenance and prompt memoization. Includes full pack,
    /// activation and rule definitions, independent of list order. Descriptions, categories
    /// and severities change identity even without a pack-version bump. Definitions remain
    /// available through GetRulebook, not appended to the system prompt.
    /// </summary>
    private static string ComputeVersionHash(IEnumerable<RulePack> packs)
    {
        var canonical = JsonSerializer.SerializeToUtf8Bytes(packs.OrderBy(p => p.Id, StringComparer.Ordinal)
            .Select(p => new
            {
                p.Id, p.Title, p.Version,
                Activation = new
                {
                    p.Activation.Always,
                    Extensions = p.Activation.Extensions.Order(StringComparer.Ordinal).ToArray(),
                    PathPatterns = p.Activation.PathPatterns.Order(StringComparer.Ordinal).ToArray(),
                    RootFiles = p.Activation.RootFiles.Order(StringComparer.Ordinal).ToArray(),
                },
                Rules = p.Rules.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray(),
            }).ToArray());
        return Convert.ToHexString(SHA256.HashData(canonical))[..12];
    }
}

public sealed class RuleBookComposer
{
    private const string ResourcePrefix = "ReviewForge.Core.Reasoning.Rules.";
    private static readonly JsonSerializerOptions JsonOptions = new() {PropertyNameCaseInsensitive = true};

    private static readonly Lazy<IReadOnlyList<RulePack>> EmbeddedPacks =
        new(LoadEmbeddedPacksCore, LazyThreadSafetyMode.ExecutionAndPublication);

    public RuleBook Compose(IReadOnlyList<string> changedFiles, IReadOnlyList<string> repoRootFiles, string? overridesPath = null)
    {
        var packs = EmbeddedPacks.Value;
        if (string.IsNullOrWhiteSpace(overridesPath) || !Directory.Exists(overridesPath))
        {
            // Fast path: filter the immutable embedded set, no dictionary building.
            var activePacks = packs.Where(p => IsActive(p, changedFiles, repoRootFiles))
                .OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();
            ValidateGeneralPack(packs, activePacks);
            return new RuleBook(activePacks);
        }

        var overrides = LoadOverrides(overridesPath);
        var merged = packs.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var overridePack in overrides)
        {
            if (!merged.ContainsKey(overridePack.Id) || replaced.Contains(overridePack.Id))
            {
                if (replaced.Contains(overridePack.Id))
                {
                    var current = merged[overridePack.Id];
                    var rules = current.Rules.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase);
                    foreach (var rule in overridePack.Rules) rules[rule.Id] = rule;
                    merged[overridePack.Id] = overridePack with {Rules = rules.Values.ToArray()};
                }
                else
                {
                    merged[overridePack.Id] = overridePack;
                    replaced.Add(overridePack.Id);
                }
            }
            else
            {
                merged[overridePack.Id] = overridePack;
                replaced.Add(overridePack.Id);
            }
        }

        var active = merged.Values.Where(p => IsActive(p, changedFiles, repoRootFiles))
            .OrderBy(p => p.Id, StringComparer.Ordinal).ToArray();
        ValidateGeneralPack(merged.Values, active);
        return new RuleBook(active);
    }

    private static void ValidateGeneralPack(IEnumerable<RulePack> packs, IEnumerable<RulePack> active)
    {
        var general = packs.FirstOrDefault(p => p.Id.Equals("general", StringComparison.OrdinalIgnoreCase));
        if (general is null || !general.Rules.Any(r => r.Id.Equals("general.other", StringComparison.OrdinalIgnoreCase) && r.Enabled))
            throw new InvalidOperationException("rulebook must contain enabled rule 'general.other'");
        if (!active.Any(p => p.Id.Equals("general", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("general rule pack must be active");
    }

    private static bool IsActive(RulePack pack, IReadOnlyList<string> changedFiles, IReadOnlyList<string> rootFiles)
    {
        if (pack.Activation.Always) return true;
        var files = changedFiles.Select(RepoPath.Normalize).ToArray();
        return files.Any(file => pack.Activation.Extensions.Any(ext => file.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                                 || pack.Activation.PathPatterns.Any(pattern => files.Any(f => GlobMatch(pattern, f))))
               || rootFiles.Select(Path.GetFileName).Any(root => pack.Activation.RootFiles.Any(expected => string.Equals(root, expected, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool GlobMatch(string pattern, string value)
    {
        var normalizedPattern = RepoPath.Normalize(pattern);
        var candidate = normalizedPattern.Contains("/", StringComparison.Ordinal)
            ? value
            : Path.GetFileName(value).Replace('\\', '/');
        var regex = "^" + Regex.Escape(normalizedPattern).Replace("\\*\\*", ".*").Replace("\\*", "[^/]*") + "$";
        return Regex.IsMatch(candidate, regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static IReadOnlyList<RulePack> LoadEmbeddedPacksCore()
    {
        var assembly = Assembly.GetExecutingAssembly();
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))
            .Select(name => Deserialize(assembly.GetManifestResourceStream(name)!, name)).ToArray();
    }

    private static IReadOnlyList<RulePack> LoadOverrides(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return [];
        return Directory.EnumerateFiles(path, "*.json").OrderBy(p => p, StringComparer.Ordinal)
            .Select(file => Deserialize(File.OpenRead(file), file)).ToArray();
    }

    private static RulePack Deserialize(Stream stream, string source)
    {
        using (stream)
        {
            return JsonSerializer.Deserialize<RulePack>(stream, JsonOptions)
                   ?? throw new InvalidOperationException($"rule pack '{source}' is empty");
        }
    }
}
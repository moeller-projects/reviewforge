using System.ComponentModel.DataAnnotations;
using ReviewForge.Core.OrgContext;

namespace ReviewForge.Service;

public sealed record OrgContextOptions : OrgContextPolicy, IValidatableObject
{
    public const string SectionName = "OrgContext";

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ToolsEnabled && !Enabled) yield return new("OrgContext:ToolsEnabled requires Enabled=true.");
        if (SyncInterval < TimeSpan.FromMinutes(5) || SyncInterval > TimeSpan.FromHours(24)) yield return new("OrgContext:SyncInterval must be 5 minutes–24 hours.");
        if (SyncConcurrency is < 1 or > 8) yield return new("OrgContext:SyncConcurrency must be 1–8.");
        if (SearchTimeoutSeconds is < 1 or > 60) yield return new("OrgContext:SearchTimeoutSeconds must be 1–60.");
        if (MaxHitsPerSearch is < 1 or > 500) yield return new("OrgContext:MaxHitsPerSearch must be 1–500.");
        if (MaxSearchesPerRun is < 1 or > 100) yield return new("OrgContext:MaxSearchesPerRun must be 1–100.");
        if (MaxReadsPerRun is < 1 or > 200) yield return new("OrgContext:MaxReadsPerRun must be 1–200.");
        if (MaxRepositorySizeMb < 1 || MaxFileBytes < 1) yield return new("OrgContext size limits must be positive.");
        if (string.IsNullOrWhiteSpace(RipgrepPath) || RipgrepPath.Contains('\0')) yield return new("OrgContext:RipgrepPath must name an executable.");
        if (ExcludeProjects is null || ExcludeRepositories is null || ExcludeGlobs is null
            || ExcludeProjects.Any(string.IsNullOrWhiteSpace) || ExcludeRepositories.Any(string.IsNullOrWhiteSpace)
            || ExcludeGlobs.Any(g => string.IsNullOrWhiteSpace(g) || g.StartsWith('!') || g.Contains('\0')))
            yield return new("OrgContext exclusions must be nonempty names/globs; globs must not start with !.");
    }
}

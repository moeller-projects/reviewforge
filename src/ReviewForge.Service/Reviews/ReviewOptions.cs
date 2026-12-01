using System.ComponentModel.DataAnnotations;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReasoningEffort = Microsoft.Extensions.AI.ReasoningEffort;

namespace ReviewForge.Service;

/// <summary>Review pipeline limits, prompts, output policy, and agent tool budgets.</summary>
public sealed class ReviewOptions
{
    public const string SectionName = "Review";

    /// <summary>Optional path to a system-prompt override file.</summary>
    public string? PromptOverridePath { get; init; }

    /// <summary>Optional directory containing rule-pack JSON overrides.</summary>
    public string? RuleSetsPath { get; init; }

    /// <summary>Maximum review context size passed to the agent.</summary>
    public int MaxContextTokens { get; init; } = 150_000;

    /// <summary>Review-agent iteration cap.</summary>
    public int MaxIterations { get; init; } = 30;

    /// <summary>Reviewer vote on clean runs: NoResponse | Approved | ApprovedWithSuggestions | None.</summary>
    public string CleanRunVote { get; init; } = "NoResponse";

    /// <summary>Include suggested-fix prose in published findings. Stored suggestions and auto-fix blocks are unchanged.</summary>
    public bool IncludeSuggestedFix { get; init; } = true;

    internal static bool IsValidCleanRunVote(string? value)
        => value is not null
           && (value.Equals("None", StringComparison.OrdinalIgnoreCase)
               || value.Equals(nameof(ReviewerVote.NoResponse), StringComparison.OrdinalIgnoreCase)
               || value.Equals(nameof(ReviewerVote.Approved), StringComparison.OrdinalIgnoreCase)
               || value.Equals(nameof(ReviewerVote.ApprovedWithSuggestions), StringComparison.OrdinalIgnoreCase));

    /// <summary>Provider reasoning effort; unset keeps the provider default.</summary>
    public ReasoningEffort? ReasoningEffort { get; init; }

    /// <summary>Enables argument-length debug breadcrumbs; the logging category must also be Debug.</summary>
    public bool AgentDebugLogging { get; init; }

    /// <summary>Total diff budget for the review prompt (~50k tokens); oversized diffs are truncated with a marker.</summary>
    public int MaxDiffChars { get; init; } = 200_000;

    /// <summary>Per-file diff budget; files over it keep their header plus a bounded prefix.</summary>
    public int MaxDiffCharsPerFile { get; init; } = 40_000;

    /// <summary>Extra diff exclusion globs; replace the default set when set (array replace, not merge).</summary>
    public string[]? DiffExcludeGlobs { get; init; }

    /// <summary>Total diff byte budget; oversized diffs are truncated with a marker.</summary>
    public long MaxDiffBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>Per-file diff byte budget.</summary>
    public int MaxDiffBytesPerFile { get; init; } = 256 * 1024;

    /// <summary>Skips the LLM call for iterations with no reviewable additions and no open threads.</summary>
    public bool TrivialDiffSkipEnabled { get; init; } = true;

    /// <summary>Aggregate wall-clock budget (ms) for one agent Grep call.</summary>
    [Range(1, 600_000)]
    public int GrepMaxMs { get; init; } = RepoReadTools.DefaultGrepMaxMs;

    /// <summary>Aggregate line budget for one agent Grep call.</summary>
    [Range(1, 10_000_000)]
    public int GrepMaxLines { get; init; } = RepoReadTools.DefaultGrepMaxLines;

    public ReviewEnrichmentOptions Enrichment { get; init; } = new();
}

public sealed class ReviewEnrichmentOptions
{
    public bool SymbolUsageEnabled { get; init; }
}
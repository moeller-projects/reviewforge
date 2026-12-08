using System.ComponentModel.DataAnnotations;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Pipeline;

/// <summary>Configuration for the verify-findings challenge stage (section "VerifyFindings").
/// Everything is off by default: with <see cref="Enabled"/> false the pipeline is
/// byte-identical to a run without the stage. Verification uses a bounded, independent
/// Fast-tier agent with read-only repository tools.</summary>
public sealed class VerifyFindingsOptions
{
    public const string SectionName = "VerifyFindings";

    public bool Enabled { get; init; } = false;
    public PlausibilityOptions Plausibility { get; init; } = new();

    /// <summary>Maximum findings verified per run; the rest pass unverified. Highest-severity first.</summary>
    [Range(1, 50)]
    public int MaxFindings { get; init; } = 20;

    /// <summary>File context lines quoted above and below each finding anchor.</summary>
    [Range(3, 60)]
    public int ContextLines { get; init; } = 20;

    /// <summary>Maximum chat-client invocations, including tool turns, transient retries and format repair.
    /// Codex's bounded credential-refresh resend after HTTP 401 is not a model generation.</summary>
    [Range(1, 30)]
    public int MaxIterations { get; init; } = 25;

    /// <summary>Aggregate repository/context tool-call budget for the verification session.</summary>
    [Range(1, 1000)]
    public int MaxToolCalls { get; init; } = 12;

    /// <summary>Aggregate input/output token budget; conservative estimates apply when usage is absent.</summary>
    [Range(1_000, 2_000_000)]
    public int MaxTokens { get; init; } = 1_000_000;

    /// <summary>Wall-clock cap for the entire agent session, including format repair.</summary>
    [Range(10, 3000)]
    public int TimeoutSeconds { get; init; } = 600;

    /// <summary>Hard cap on the assembled prompt; file slices are dropped beyond it.</summary>
    [Range(4_000, 100_000)]
    public int MaxPromptChars { get; init; } = 100_000;
}

public enum TheoreticalMode { Summary, Inline, Drop }

/// <summary>Likelihood grading is opt-in. Routing is a separate opt-in policy.</summary>
public sealed class PlausibilityOptions
{
    public bool Enabled { get; init; }
    public bool Route { get; init; }
    public TheoreticalMode TheoreticalMode { get; init; } = TheoreticalMode.Summary;
    public bool PlausibleBlocks { get; init; }
    public ReviewerVote NonBlockingVote { get; init; } = ReviewerVote.ApprovedWithSuggestions;

    public bool IsTheoretical(RichFinding finding) => Enabled && Route
        && !finding.RuleId.StartsWith("homoglyph/", StringComparison.Ordinal)
        && finding.Likelihood == FindingLikelihood.Theoretical;
}

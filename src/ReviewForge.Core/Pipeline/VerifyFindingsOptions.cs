using System.ComponentModel.DataAnnotations;

namespace ReviewForge.Core.Pipeline;

/// <summary>Configuration for the verify-findings challenge stage (section "VerifyFindings").
/// Everything is off by default: with <see cref="Enabled"/> false the pipeline is
/// byte-identical to a run without the stage. Verification uses a bounded, independent
/// Fast-tier agent with read-only repository tools.</summary>
public sealed class VerifyFindingsOptions
{
    public const string SectionName = "VerifyFindings";

    /// <summary>Includes verification in normal and draft reviews; never gates draft availability.</summary>
    public bool Enabled { get; init; } = false;

    /// <summary>File context lines quoted above and below each finding anchor.</summary>
    [Range(3, 60)]
    public int ContextLines { get; init; } = 20;

    /// <summary>Maximum tool-call rounds per agent invocation, excluding retries and the final response request.
    /// Format repair starts a fresh invocation with its own allowance within the stage timeout.</summary>
    [Range(1, 30)]
    public int MaxToolRounds { get; init; } = 25;

    /// <summary>Wall-clock cap for the entire agent session, including format repair.</summary>
    [Range(10, 3000)]
    public int TimeoutSeconds { get; init; } = 600;
}

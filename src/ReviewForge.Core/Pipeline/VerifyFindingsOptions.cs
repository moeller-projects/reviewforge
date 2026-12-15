using System.ComponentModel.DataAnnotations;

namespace ReviewForge.Core.Pipeline;

/// <summary>Configuration for the verify-findings challenge stage (section "VerifyFindings").
/// Everything is off by default: with <see cref="Enabled"/> false the pipeline is
/// byte-identical to a run without the stage. Verification uses a bounded, independent
/// Fast-tier agent with read-only repository tools.</summary>
public sealed class VerifyFindingsOptions
{
    public const string SectionName = "VerifyFindings";

    public bool Enabled { get; init; } = false;

    /// <summary>File context lines quoted above and below each finding anchor.</summary>
    [Range(3, 60)]
    public int ContextLines { get; init; } = 20;

    /// <summary>Maximum chat-client invocations, including tool turns, transient retries and format repair.
    /// Codex's bounded credential-refresh resend after HTTP 401 is not a model generation.</summary>
    [Range(1, 30)]
    public int MaxIterations { get; init; } = 25;

    /// <summary>Wall-clock cap for the entire agent session, including format repair.</summary>
    [Range(10, 3000)]
    public int TimeoutSeconds { get; init; } = 600;
}

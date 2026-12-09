using System.Diagnostics.CodeAnalysis;

namespace ReviewForge.Core.Domain;

/// <summary>Summary of the last completed run for a PR, as stored by IFindingStore.</summary>
/// <param name="Pr">Pull-request identity the run belongs to.</param>
/// <param name="HeadSha">Reviewed head commit SHA.</param>
/// <param name="CompletedAt">When the run finished (local clock).</param>
/// <param name="FindingKeys">Dedupe keys of the findings accepted by that run.</param>
/// <param name="Findings">Full finding rows of that run; lets the next run carry them forward so the
/// known-key set does not decay to accepted-findings-only. Null when loaded from a
/// source that only has keys.</param>
/// <param name="LastObservedCommentAt">Newest human-comment timestamp (ADO server time) the run observed
/// at fetch; system events and bot comments do not advance this watermark. The gate compares future
/// human-comment timestamps against this instead of the local-clock CompletedAt. Legacy rows may
/// contain the newest timestamp of any comment; null rows fall back to CompletedAt.</param>
[ExcludeFromCodeCoverage]
public sealed record PriorRun(
    PrKey Pr,
    string HeadSha,
    DateTimeOffset CompletedAt,
    IReadOnlyList<string> FindingKeys,
    IReadOnlyList<StoredFinding>? Findings = null,
    DateTimeOffset? LastObservedCommentAt = null);

/// <summary>A full run record persisted by IFindingStore.</summary>
[ExcludeFromCodeCoverage]
public sealed record ReviewRun(
    Guid Id,
    PrKey Pr,
    string HeadSha,
    ReviewKind Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    bool Success,
    IReadOnlyList<StoredFinding> Findings,
    DateTimeOffset? LastObservedCommentAt = null,
    string Pipeline = "Review",
    // Null = legacy/unavailable; empty = captured with no recorded candidates.
    IReadOnlyList<FindingObservation>? FindingObservations = null,
    RunDiagnostics? Diagnostics = null);

[ExcludeFromCodeCoverage]
public sealed record StoredFinding(
    string DedupeKey,
    string RuleId,
    string Severity,
    string Title,
    string? FilePath,
    int? Line,
    int? ThreadId,
    // Serialized AppliedFix for fixes applied this run; null for plain findings.
    // Commanded fixes ("thread-{id}" keys) are audit-only rows.
    string? AppliedFixJson = null,
    string? FindingJson = null,
    bool Published = false,
    // Durable host-write intent, independent of candidate-observation availability.
    // An unconfirmed attempt is reconciled, never automatically reposted.
    bool PublicationAttempted = false,
    FindingPublicationIntent? PublicationIntent = null,
    string? PublicationRetiredReason = null);
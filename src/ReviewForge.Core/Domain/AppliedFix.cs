namespace ReviewForge.Core.Domain;

/// <summary>A deterministic fix that passed all gates this run and will be published as a suggestion.</summary>
public sealed record AppliedFix(
    string DedupeKey, // finding key, or "thread-{ThreadId}" for commanded fixes
    FixProposal Proposal)
{
    /// <summary>Prefix of audit-only keys for commanded fixes; never a finding identity.</summary>
    public const string CommandKeyPrefix = "thread-";

}

namespace ReviewForge.Core.Domain;

/// <summary>A deterministic fix that passed all gates this run and will be published as a suggestion.</summary>
public sealed record AppliedFix(string DedupeKey, FixProposal Proposal);

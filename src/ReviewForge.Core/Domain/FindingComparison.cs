namespace ReviewForge.Core.Domain;

public enum FindingComparisonStatus { NoMatch, Uncertain, Duplicate }

/// <summary>A head-scoped assessment against open PR discussion, independent of validation and approval.</summary>
public sealed record FindingComparison(string HeadSha, FindingComparisonStatus Status,
    IReadOnlyList<int> ThreadIds, string Reason, DateTimeOffset CheckedAt);

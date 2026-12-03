namespace ReviewForge.Core.Domain;

public enum FindingDuplicateStatus { NoMatch, Uncertain, Duplicate }

public sealed record FindingDuplicateAssessment(
    Guid RunId, string FindingId, string HeadSha, FindingDuplicateStatus Status,
    IReadOnlyList<int> ThreadIds, string Reason, DateTimeOffset CheckedAt);

public sealed record FindingDuplicateOverride(
    Guid RunId, string FindingId, string HeadSha, string Actor, DateTimeOffset CreatedAt);

namespace ReviewForge.Core.Domain;

public sealed record PublishFindingSelection(string FindingId, long ExpectedDecisionVersion);
public enum PublishFindingStatus { Posted, AlreadyPosted, Failed, Unknown, NotAttempted, SuppressedDuplicate }
public sealed record PublishFindingOutcome(string FindingId, PublishFindingStatus Status, int? ThreadId = null)
{
    public FindingComparison? Comparison { get; init; }
}
public sealed record PublishSelectedDraftResult(bool Accepted, string? ErrorCode, IReadOnlyList<PublishFindingOutcome> Findings)
{
    public int PostedCount => Findings.Count(f => f.Status == PublishFindingStatus.Posted);
    public int AlreadyPostedCount => Findings.Count(f => f.Status == PublishFindingStatus.AlreadyPosted);
    public int FailedCount => Findings.Count(f => f.Status == PublishFindingStatus.Failed);
    public int UnknownCount => Findings.Count(f => f.Status == PublishFindingStatus.Unknown);
    public int NotAttemptedCount => Findings.Count(f => f.Status == PublishFindingStatus.NotAttempted);
}

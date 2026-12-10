namespace ReviewForge.Core.Domain;

/// <summary>One fixed thread outcome captured before its resolve push.</summary>
public sealed record ResolvePushIntentAction(
    int ThreadId, TriageVerdict Verdict, ResolutionOutcome Outcome,
    string CommitSha, string CommitSubject, string ReplyText);

/// <summary>Run-scoped, immutable proof request for one Resolve push. Confirmation and reply
/// markers change as recovery observes remote/host outcomes; the captured payload does not.</summary>
public sealed record ResolvePushIntent(
    Guid RunId,
    string PinnedHeadSha,
    string BranchName,
    IReadOnlyList<string> CommitShas,
    IReadOnlyList<ResolvePushIntentAction> Actions,
    string SummaryText,
    bool CloseSummary,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ConfirmedAt,
    IReadOnlySet<int> RepliedThreadIds,
    bool SummaryPosted)
{
    public const int MaxActions = 50;
    public const int MaxReplyPayloadChars = 64_000;
}

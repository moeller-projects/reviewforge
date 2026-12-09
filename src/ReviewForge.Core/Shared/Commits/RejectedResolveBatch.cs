using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Commits;

/// <summary>Validates the complete ordinary-resolve batch before recording a definitive push rejection.</summary>
public static class RejectedResolveBatch
{
    public static void Validate(Guid runId, IReadOnlyList<ResolveAction> actions,
        IReadOnlyList<ResolveAction> previous, IReadOnlyList<PushedFix> canonical)
    {
        var rejected = actions.Where(a => a.Outcome == ResolutionOutcome.PushFailed && a.CommitSha is not null).ToArray();
        if (actions.Count == 0 || actions.Select(a => a.ThreadId).Distinct().Count() != actions.Count
            || previous.Count != actions.Count || rejected.Length == 0 || canonical.Count != rejected.Length
            || actions.Any(a => a.RunId != runId || a.Outcome == ResolutionOutcome.Fixed
                || a.ReplyPosted || a.ReplyAttempted || string.IsNullOrWhiteSpace(a.ReplyText)))
            throw new InvalidOperationException("Incomplete rejected resolve batch.");
        foreach (var action in actions)
        {
            var original = previous.SingleOrDefault(a => a.ThreadId == action.ThreadId);
            if (original is null || original.RunId != runId || original.ReplyPosted || original.ReplyAttempted
                || original.CommitSha != action.CommitSha || original.CreatedAt != action.CreatedAt || original.Verdict != action.Verdict
                || (rejected.Contains(action) ? original.Outcome != ResolutionOutcome.Fixed
                    : original.Outcome != action.Outcome || original.ReplyText != action.ReplyText))
                throw new InvalidOperationException("Rejected resolve action conflicts with its original intent.");
        }
        foreach (var action in rejected)
        {
            var matches = canonical.Where(row => row.ThreadId == action.ThreadId).ToArray();
            if (matches.Length != 1 || matches[0] is not { Pushed: false, ReplyPosted: false } row
                || row.RunId != runId || row.DedupeKey != $"resolve:{action.ThreadId}" || row.CommitSha != action.CommitSha)
                throw new InvalidOperationException("Rejected resolve canonical intent conflicts with its actions.");
        }
    }
}

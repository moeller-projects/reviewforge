using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Pipeline;

/// <summary>Pure target selection from publication evidence, not the processed-comment snapshot.</summary>
internal sealed record FindingPublicationPlan(
    IReadOnlyList<RichFinding> ToPost,
    IReadOnlyList<RichFinding> Updates,
    IReadOnlyList<(string Key, int ThreadId)> LegacyLiveThreads,
    IReadOnlyDictionary<string, int> RegressedThreadIds,
    IReadOnlyList<(string Key, int ThreadId, string Body)> LiveFixedReplies,
    IReadOnlyList<RichFinding> SuppressedLegacyFindings)
{
    public static FindingPublicationPlan Create(
        IReadOnlyList<RichFinding> findings,
        IReadOnlyList<ReviewThread> threads,
        IReadOnlyCollection<string> regressedKeys,
        Guid runId,
        string headSha,
        string botId)
    {
        var legacyKeys = findings.Where(f => f.Comparison is null)
            .Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
        var liveThreadKeys = threads
            .Where(t => t.DedupeKey is not null
                        && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
            .Select(t => t.DedupeKey!)
            .ToHashSet(StringComparer.Ordinal);
        var regressedThreadIds = threads
            .Where(t => t.DedupeKey is not null
                        && legacyKeys.Contains(t.DedupeKey)
                        && regressedKeys.Contains(t.DedupeKey)
                        && t.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed)
            .ToDictionary(t => t.DedupeKey!, t => t.Id, StringComparer.Ordinal);

        var updates = findings.Where(f => !f.IsDuplicate && f.Comparison is not null
                && f.DedupeKey is not null && !regressedThreadIds.ContainsKey(f.DedupeKey))
            .Where(f => FindingPublication.FindPosted(threads, runId, headSha, f, botId) is not null
                || FindingPublication.FindUpdateTarget(threads, f, botId) is not null)
            .ToList();
        var updateKeys = updates.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        var toPost = findings.Where(f => !f.IsDuplicate)
            .Where(f => f.DedupeKey is null || (!updateKeys.Contains(f.DedupeKey)
                && !regressedThreadIds.ContainsKey(f.DedupeKey)
                && (f.Comparison is not null || !liveThreadKeys.Contains(f.DedupeKey))))
            .ToList();

        var suppressed = findings.Where(f => f.Comparison is null && f.DedupeKey is not null
            && liveThreadKeys.Contains(f.DedupeKey)).ToList();
        var legacyLiveThreads = suppressed.Where(f => !f.IsDuplicate)
            .Select(f => (Key: f.DedupeKey!, ThreadId: LiveThread(f.DedupeKey!).Id)).ToList();
        // Legacy fixes reply to live threads; compared suggestions need their own fix-range anchor.
        var liveFixedReplies = suppressed
            .Where(f => !f.IsDuplicate && f.AppliedFix is not null && !regressedThreadIds.ContainsKey(f.DedupeKey!))
            .Select(f => (Key: f.DedupeKey!, ThreadId: LiveThread(f.DedupeKey!).Id,
                Body: FixCommentFormatter.FormatFixedFinding(f, f.AppliedFix!))).ToList();

        return new(toPost, updates, legacyLiveThreads, regressedThreadIds, liveFixedReplies, suppressed);

        ReviewThread LiveThread(string key) => threads.First(t => t.DedupeKey == key
            && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending);
    }
}

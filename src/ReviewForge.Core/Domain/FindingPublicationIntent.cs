namespace ReviewForge.Core.Domain;

/// <summary>Versioned immutable finding operation in the existing attempt/receipt ledger.
/// Source envelopes can reference this same frozen target; progress stays on the finding row.</summary>
public sealed record FindingPublicationIntent(int Format, string HeadSha, string WriterId,
    string FindingId, string DedupeKey, FixSourceTargetIntent Target, FixSourceComment? ExistingRoot,
    ReviewThreadStatus? ExistingStatus, bool IncludeSuggestedFix)
{
    public void Validate()
    {
        if (Format != 1 || string.IsNullOrWhiteSpace(HeadSha) || string.IsNullOrWhiteSpace(WriterId) ||
            string.IsNullOrWhiteSpace(FindingId) || string.IsNullOrWhiteSpace(DedupeKey) || Target is null ||
            string.IsNullOrWhiteSpace(Target.NewBody) || string.IsNullOrWhiteSpace(Target.UpdateBody) ||
            !ValidAnchor(Target.NewAnchor) || !ValidAnchor(Target.ExistingAnchor) || Target.ExistingThreadId is <= 0 ||
            (Target.ExistingThreadId is not null && (ExistingRoot is not { Origin: ThreadCommentOrigin.Bot } ||
                ExistingRoot.AuthorId != WriterId || ExistingStatus is not (ReviewThreadStatus.Active or ReviewThreadStatus.Pending or ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed) || Target.ExistingBody is null ||
                FixSourceComment.From(new(WriterId, string.Empty, ThreadCommentOrigin.Bot, Target.ExistingBody, ExistingRoot.PublishedAt)) != ExistingRoot)) ||
            (Target.ExistingThreadId is null && (ExistingRoot is not null || ExistingStatus is not null || Target.ExistingBody is not null || Target.ExistingAnchor is not null)))
            throw new InvalidOperationException("Invalid frozen finding publication intent.");
    }

    private static bool ValidAnchor(ThreadAnchor? anchor) => anchor is null ||
        !string.IsNullOrWhiteSpace(anchor.FilePath) && anchor.StartLine > 0 && anchor.EndLine >= anchor.StartLine;

    public bool MatchesTarget(ReviewThread thread) => thread.Id == Target.ExistingThreadId &&
        thread.DedupeKey == DedupeKey && thread.Anchor == Target.ExistingAnchor &&
        FixSourceComment.From(thread.Comments.FirstOrDefault(c => c.Origin != ThreadCommentOrigin.System)) == ExistingRoot;

    public ReviewThread? FindReceipt(IEnumerable<ReviewThread> threads, string currentWriter)
    {
        Validate();
        if (currentWriter != WriterId) return null;
        return threads.FirstOrDefault(t => Target.ExistingThreadId is not null
            ? MatchesTarget(t) && t.Comments.Any(c => c.IsBot && c.AuthorId == WriterId && c.Text == Target.UpdateBody)
            : t.DedupeKey == DedupeKey && t.Anchor == Target.NewAnchor &&
                t.Comments.FirstOrDefault(c => c.Origin != ThreadCommentOrigin.System) is { IsBot: true } root &&
                root.AuthorId == WriterId && root.Text == Target.NewBody);
    }
}

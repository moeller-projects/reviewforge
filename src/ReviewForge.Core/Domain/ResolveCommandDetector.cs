namespace ReviewForge.Core.Domain;

public static class ResolveCommandDetector
{
    public const string Prefix = "/resolve";
    public const string FixPrefix = "/fixit";
    public const int MaxFixInstructionChars = 300;
    public const int MaxFixQuotedCommentChars = 1000;

    /// <summary>Fix commands require an active anchor and the last non-system comment to be
    /// human; unlike resolve, a bot reply prevents retriggering.</summary>
    public static IReadOnlyList<FixCommand> ScanFixCommands(
        IReadOnlyList<ReviewThread> threads, string prCreatorId, DateTimeOffset? watermark)
    {
        var commands = new List<FixCommand>();
        foreach (var thread in threads)
        {
            if (thread.Status != ReviewThreadStatus.Active || thread.Anchor is null)
                continue;
            var last = thread.LastNonSystemComment;
            if (last is null || !last.IsHuman || prCreatorId.Length == 0
                || !string.Equals(last.AuthorId, prCreatorId, StringComparison.OrdinalIgnoreCase)
                || (watermark is { } at && last.PublishedAt <= at))
                continue;
            var text = last.Text.Trim();
            if (!HasToken(text, FixPrefix)) continue;
            var instruction = text.Length > FixPrefix.Length ? text[FixPrefix.Length..].Trim() : null;
            if (instruction?.Length > MaxFixInstructionChars)
                instruction = instruction[..MaxFixInstructionChars];
            var quoted = thread.Comments.LastOrDefault(c => c.IsHuman
                && !c.Text.Trim().StartsWith(FixPrefix, StringComparison.OrdinalIgnoreCase))?.Text ?? string.Empty;
            if (quoted.Length > MaxFixQuotedCommentChars)
                quoted = quoted[..MaxFixQuotedCommentChars] + "…";
            commands.Add(new FixCommand(thread.Id, thread.Anchor, instruction, quoted));
        }
        return commands;
    }

    private static bool HasToken(string text, string prefix)
        => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
           && (text.Length == prefix.Length || char.IsWhiteSpace(text[prefix.Length]));

    public static IReadOnlyList<ResolveCommand> Scan(
        IReadOnlyList<ReviewThread> threads,
        string creatorId,
        DateTimeOffset? watermark)
    {
        var commands = new List<ResolveCommand>();
        foreach (var thread in threads)
        {
            if (Find(thread, creatorId, watermark) is { } command)
                commands.Add(command);
        }

        return commands;
    }

    internal static ResolveCommand? Find(
        ReviewThread thread,
        string creatorId,
        DateTimeOffset? watermark)
    {
        if (thread.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed || thread.Comments.Count == 0)
            return null;
        var last = thread.Comments.LastOrDefault(comment => comment.IsHuman);
        if (last is null || !string.Equals(last.AuthorId, creatorId, StringComparison.OrdinalIgnoreCase)
                       || (watermark is { } at && last.PublishedAt <= at))
            return null;
        var text = last.Text.TrimStart();
        if (!HasToken(text, Prefix))
            return null;
        return new ResolveCommand(thread.Id,
            text.Length <= Prefix.Length ? string.Empty : text[Prefix.Length..].Trim(), last.PublishedAt);
    }
}

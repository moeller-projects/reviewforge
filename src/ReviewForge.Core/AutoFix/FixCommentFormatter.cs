using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.AutoFix;

/// <summary>Markdown rendering for published auto-fixes and fix replies.</summary>
public static class FixCommentFormatter
{
    public static string FormatFixedFinding(RichFinding finding, AppliedFix fix, ITextTemplateRenderer? renderer = null)
        => FormatFinding(finding, fix, renderer ?? ScribanTextTemplateRenderer.Default);

    public static string FormatCommittedFix(RichFinding finding, AppliedFix fix, ITextTemplateRenderer? renderer = null)
        => FormatFinding(finding, fix, renderer ?? ScribanTextTemplateRenderer.Default);

    private static string FormatFinding(RichFinding finding, AppliedFix fix, ITextTemplateRenderer renderer)
        => renderer.Render("Comments/fixed-finding", new
        {
            Preamble = CommentFormatter.BotPreamble,
            finding.Title,
            finding.Severity,
            finding.RuleId,
            finding.Category,
            Description = finding.Description.Trim(),
            fix.Proposal.Rationale,
            CommittedLine = fix.CommitSha is null ? null : CommittedFixLine(fix.CommitSha,
                fix.CommitSubject ?? string.Empty, fix.Proposal.Origin == FixOrigin.LlmCommanded, renderer),
            Fence = SuggestionFence(fix.Proposal.Replacement),
            fix.Proposal.Replacement,
        });

    /// <summary>Stable sentence also used by commit and publication reconciliation.</summary>
    public static string CommittedFixLine(string commitSha, string commitSubject, bool aiDrafted = false,
        ITextTemplateRenderer? renderer = null)
        => (renderer ?? ScribanTextTemplateRenderer.Default).Render("Comments/committed-fix-line", new
        {
            ShortSha = commitSha[..Math.Min(7, commitSha.Length)],
            Subject = commitSubject,
            AiDrafted = aiDrafted,
        });

    public static string FormatCommittedFixReply(string commitSha, string commitSubject, bool aiDrafted = false,
        ITextTemplateRenderer? renderer = null)
    {
        renderer ??= ScribanTextTemplateRenderer.Default;
        return renderer.Render("Comments/committed-fix-reply", new
        {
            Preamble = CommentFormatter.BotPreamble,
            CommittedLine = CommittedFixLine(commitSha, commitSubject, aiDrafted, renderer),
        }).TrimEnd();
    }

    public static string FormatFixedFinding(FixProposal fix, string threadExcerpt, ITextTemplateRenderer? renderer = null)
        => (renderer ?? ScribanTextTemplateRenderer.Default).Render("Comments/requested-fix", new
        {
            Preamble = CommentFormatter.BotPreamble,
            ThreadId = fix.SourceThreadId,
            fix.Rationale,
            Excerpt = OneLine(threadExcerpt),
            Fence = SuggestionFence(fix.Replacement),
            fix.Replacement,
        });

    private static string SuggestionFence(string replacement)
    {
        var longestRun = 0;
        var currentRun = 0;
        foreach (var character in replacement)
        {
            if (character == '`')
            {
                currentRun++;
                longestRun = Math.Max(longestRun, currentRun);
            }
            else
            {
                currentRun = 0;
            }
        }

        return new string('`', Math.Max(3, longestRun + 1));
    }

    private static string OneLine(string text)
    {
        var collapsed = text.Replace("\r", " ").Replace("\n", " ").Trim();
        const int max = 200;
        return collapsed.Length <= max ? collapsed : collapsed[..max] + "…";
    }
}

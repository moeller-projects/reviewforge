using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.AutoFix;

/// <summary>Markdown rendering for published deterministic suggestions.</summary>
public static class FixCommentFormatter
{
    public static string FormatFixedFinding(RichFinding finding, AppliedFix fix, ITextTemplateRenderer? renderer = null)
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
            Fence = SuggestionFence(fix.Proposal.Replacement),
            fix.Proposal.Replacement,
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

}

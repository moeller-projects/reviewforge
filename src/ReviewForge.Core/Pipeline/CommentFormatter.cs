using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline;

/// <summary>Markdown rendering of findings and run summaries for PR comments.</summary>
public static class CommentFormatter
{
    /// <summary>Stable attribution and retry-dedupe marker, never agent-controlled.</summary>
    public static string BotPreamble { get; } = ScribanTextTemplateRenderer.Default.Render("Comments/bot-preamble");

    public static string WithBotPreamble(string text) => WithBotPreamble(text, ScribanTextTemplateRenderer.Default);

    public static string WithBotPreamble(string text, ITextTemplateRenderer renderer)
        => renderer.Render("Comments/bot-comment", new
        {
            Preamble = BotPreamble,
            Text = text.Trim(),
        });

    public static string FormatFinding(RichFinding finding, bool includeSuggestedFix = true,
        ITextTemplateRenderer? renderer = null)
    {
        var body = finding.AppliedFix is { } fix
            ? FixCommentFormatter.FormatFixedFinding(finding, fix, renderer)
            : (renderer ?? ScribanTextTemplateRenderer.Default).Render("Comments/finding", new
        {
            Preamble = BotPreamble,
            Icon = SeverityIcon(finding.Severity),
            finding.IsRegression,
            finding.Title,
            finding.Severity,
            finding.RuleId,
            finding.Category,
            Likelihood = finding.Likelihood == FindingLikelihood.Unknown ? string.Empty : finding.Likelihood.ToString(),
            LikelihoodIcon = LikelihoodIcon(finding.Likelihood),
            Description = finding.Description.Trim(),
            Suggestion = includeSuggestedFix ? Present(finding.Suggestion) : string.Empty,
            finding.AnchorDowngraded,
            Path = finding.Anchor?.FilePath,
            finding.Anchor?.StartLine,
        });
        return finding.PublicationMarker is { } marker ? body + "\n\n" + marker : body;
    }

    public static string FormatSummary(
        ReviewResult result,
        IReadOnlyList<WorkItem> workItems,
        IReadOnlyList<int> unansweredThreads,
        ReviewKind kind,
        int appliedFixCount = 0,
        ITextTemplateRenderer? renderer = null,
        int duplicateCount = 0,
        OrgContextDiagnostic? orgContext = null)
        => (renderer ?? ScribanTextTemplateRenderer.Default).Render("Comments/review-summary", new
        {
            Preamble = BotPreamble,
            IsFull = kind == ReviewKind.Full,
            FindingCount = result.Findings.Count,
            DuplicateCount = duplicateCount,
            result.ReviewDepth,
            AppliedFixCount = appliedFixCount,
            PrSummary = Present(result.Narrative.PrSummary),
            ReviewSummary = Present(result.Narrative.ReviewSummary),
            HasOrgContextUsage = orgContext is { Searches: > 0 } or { Reads: > 0 },
            OrgContextSummary = orgContext?.Summary,
            VerificationSummary = Present(result.Narrative.VerificationSummary),
            SeverityCounts = new[] { "critical", "high", "medium", "low", "info" }
                .Select(severity => new
                {
                    Severity = severity,
                    Icon = SeverityIcon(severity),
                    Count = result.Findings.Count(f => string.Equals(f.Severity, severity, StringComparison.OrdinalIgnoreCase)),
                }).Where(group => group.Count > 0).ToArray(),
            AcceptanceCriteria = (workItems.Count > 0 ? result.Narrative.AcceptanceCriteria ?? [] : [])
                .Select(verdict => new
                {
                    verdict.WorkItemId,
                    verdict.Criterion,
                    Icon = verdict.Status switch { AcStatus.Met => "✅", AcStatus.Unmet => "❌", _ => "❓" },
                    Evidence = Present(verdict.Evidence),
                }).ToArray(),
            HasGoodPractices = result.Narrative.GoodPractices is { Length: > 0 },
            GoodPractices = result.Narrative.GoodPractices?.Where(item => !string.IsNullOrWhiteSpace(item))
                .Select(item => item.Trim()).ToArray() ?? [],
            Uncertainties = result.Uncertainties.Select(item => new { item.Topic, item.Question }).ToArray(),
            UnansweredCount = unansweredThreads.Count,
            UnansweredThreads = string.Join(", ", unansweredThreads.Select(id => $"#{id}")),
        });

    private static string Present(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    private static string LikelihoodIcon(FindingLikelihood likelihood)
        => likelihood switch
        {
            FindingLikelihood.Expected => "👣",
            FindingLikelihood.Plausible => "🔎",
            FindingLikelihood.Theoretical => "💭",
            _ => string.Empty,
        };

    private static string SeverityIcon(string severity)
        => severity.ToLowerInvariant() switch
        {
            "critical" => "😱",
            "high" => "😨",
            "medium" => "😟",
            "low" => "🤔",
            _ => "😌",
        };
}

using System.Security.Cryptography;
using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline;

/// <summary>Exact publication provenance, independent of semantic comparison and presentation settings.</summary>
public static class FindingPublication
{
    public static string Marker(Guid runId, string headSha, RichFinding finding)
    {
        // Unlike DedupeKey, this identifies the complete report, including new impact and occurrences.
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            RunId = runId, Head = headSha.ToUpperInvariant(), finding.DedupeKey, finding.RuleId, finding.Title,
            finding.Severity, finding.Category, finding.Description, finding.Snippet, finding.Suggestion,
            finding.Anchor, finding.AnchorDowngraded, finding.AppliedFix,
        });
        return $"<!-- reviewforge-finding-v1:{Convert.ToHexString(SHA256.HashData(payload))} -->";
    }

    public static ReviewThread? FindPosted(IEnumerable<ReviewThread> threads, Guid runId, string headSha, RichFinding finding, string botId)
    {
        var marker = Marker(runId, headSha, finding);
        return threads.FirstOrDefault(t => t.DedupeKey == finding.DedupeKey && t.Comments.Any(c =>
            c.IsBot && string.Equals(c.AuthorId, botId, StringComparison.OrdinalIgnoreCase)
            && c.Text.Contains(marker, StringComparison.Ordinal)));
    }

    public static ReviewThread? FindUpdateTarget(IEnumerable<ReviewThread> threads, RichFinding finding, string botId)
        // A suggestion must get its own current fix-range anchor, never inherit an older thread's range.
        => finding.AppliedFix is { CommitSha: null } ? null : threads.FirstOrDefault(t => t.DedupeKey == finding.DedupeKey
            && t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending
            && t.Comments.FirstOrDefault(c => c.Origin != ThreadCommentOrigin.System) is { IsBot: true } root
            && string.Equals(root.AuthorId, botId, StringComparison.OrdinalIgnoreCase));

    public static string FormatUpdate(RichFinding finding, bool includeSuggestedFix = true)
        => ScribanTextTemplateRenderer.Default.Render("Comments/finding-update", new
        {
            Body = CommentFormatter.FormatFinding(finding, includeSuggestedFix),
            Path = finding.Anchor?.FilePath ?? string.Empty,
            finding.Anchor?.StartLine,
            finding.Anchor?.EndLine,
        });
}

using System.Text;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Everything the user prompt is built from — one value, no hidden state.</summary>
public sealed record PromptInput(
    PullRequest Pr,
    ReviewKind Kind,
    IReadOnlyList<WorkItem> WorkItems,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<PendingReply> PendingReplies,
    string DiffText,
    string? Enrichment,
    IReadOnlyCollection<string> ContextNames,
    int MaxDiffChars,
    int MaxDiffCharsPerFile,
    string? OrgContextSummary = null);

/// <summary>Prepares bounded, sanitized review context for the user prompt template.</summary>
public static class PromptBuilder
{
    /// <summary>Stable marker telling the agent to inspect content omitted by the diff budget.</summary>
    internal static string DiffTruncationMarker { get; } = ScribanTextTemplateRenderer.Default.Render("Prompts/diff-truncation");
    /// <summary>Delimiter pair marking PR-author-controlled bytes in the prompt.</summary>
    internal const string UntrustedBegin = "<pr-supplied-data>";
    internal const string UntrustedEnd = "</pr-supplied-data>";

    /// <summary>Strip our own delimiters so the boundary cannot be forged from inside.</summary>
    internal static string StripDelimiters(string? text)
        => string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace(UntrustedBegin, string.Empty, StringComparison.Ordinal)
                .Replace(UntrustedEnd, string.Empty, StringComparison.Ordinal);

    public static string Build(PromptInput input, ITextTemplateRenderer? renderer = null)
        => (renderer ?? ScribanTextTemplateRenderer.Default).Render("Prompts/review-user", new
        {
            Nl = Environment.NewLine,
            HasOrgContext = input.OrgContextSummary is not null,
            OrgContextSummary = PromptText.Clean(input.OrgContextSummary),
            IsFull = input.Kind == ReviewKind.Full,
            Title = PromptText.Clean(input.Pr.Title),
            HasDescription = !string.IsNullOrWhiteSpace(input.Pr.Description),
            Description = PromptText.Clean(input.Pr.Description),
            SourceCommit = input.Pr.SourceCommitSha,
            TargetCommit = input.Pr.TargetCommitSha,
            WorkItems = input.WorkItems.Select(wi => new
            {
                wi.Id,
                Type = PromptText.Clean(wi.Type),
                Title = PromptText.Clean(wi.Title),
                State = PromptText.Clean(wi.State),
                HasDescription = !string.IsNullOrWhiteSpace(wi.Description),
                Description = PromptText.Clean(wi.Description?.Trim()),
                HasAcceptanceCriteria = !string.IsNullOrWhiteSpace(wi.AcceptanceCriteria),
                AcceptanceCriteria = PromptText.Clean(wi.AcceptanceCriteria?.Trim()),
                HasReproSteps = !string.IsNullOrWhiteSpace(wi.ReproSteps),
                ReproSteps = PromptText.Clean(wi.ReproSteps?.Trim()),
                HasSystemInfo = !string.IsNullOrWhiteSpace(wi.SystemInfo),
                SystemInfo = PromptText.Clean(wi.SystemInfo?.Trim()),
                Comments = wi.Comments?.Select(FormatWorkItemComment).ToArray() ?? [],
            }).ToArray(),
            PendingReplies = input.PendingReplies.Select(reply => new
            {
                reply.ThreadId,
                DedupeKey = reply.DedupeKey is { } key ? PromptText.Clean(key) : "n/a",
                Author = PromptText.Clean(reply.Author),
                Text = PromptText.Clean(reply.Text),
            }).ToArray(),
            ChangedFiles = input.ChangedFiles.Select(PromptText.Clean).ToArray(),
            ContextNames = input.ContextNames.ToArray(),
            HasEnrichment = !string.IsNullOrWhiteSpace(input.Enrichment),
            Enrichment = StripDelimiters(input.Enrichment?.Trim()),
            Diff = PromptText.Clean(ShrinkDiff(input.DiffText.Trim(), input.MaxDiffChars, input.MaxDiffCharsPerFile)),
        });

    /// <summary>Caps diff text overall and per file, reserving room for the truncation marker.</summary>
    internal static string ShrinkDiff(string diff, int maxTotal, int maxPerFile)
    {
        // Per-file content is bounded by the whole diff, so nothing can trip either cap
        // only when both thresholds cover the entire diff.
        if (diff.Length <= maxTotal && maxPerFile >= diff.Length)
        {
            return diff;
        }

        // Fixed LF keeps the emitted length equal to the accrued count on every platform.
        const string nl = "\n";
        var markerLength = DiffTruncationMarker.Length + nl.Length;
        var result = new StringBuilder(maxTotal + 4096);
        var currentFileLength = 0;
        var markerWritten = false;
        var written = 0;

        foreach (var lineSpan in diff.AsSpan().EnumerateLines())
        {
            var fileHeader = lineSpan.StartsWith("diff --git ", StringComparison.Ordinal)
                             || lineSpan.StartsWith("+++ b/", StringComparison.Ordinal)
                             || lineSpan.StartsWith("+++ /dev/null", StringComparison.Ordinal);
            if (fileHeader)
            {
                currentFileLength = 0;
                markerWritten = false;
            }

            if (!fileHeader && currentFileLength >= maxPerFile)
            {
                // This file's body is over budget: keep the header, mark the cut, skip the rest.
                if (!markerWritten && written + markerLength <= maxTotal)
                {
                    result.Append(DiffTruncationMarker).Append(nl);
                    written += markerLength;
                }

                markerWritten = true;
                continue;
            }

            // Reserve room for the truncation marker so the accumulator never exceeds maxTotal.
            if (written + lineSpan.Length + nl.Length + markerLength > maxTotal)
            {
                if (!markerWritten && written + markerLength <= maxTotal)
                {
                    result.Append(DiffTruncationMarker).Append(nl);
                }

                break;
            }

            result.Append(lineSpan).Append(nl);
            currentFileLength += lineSpan.Length + nl.Length;
            written += lineSpan.Length + nl.Length;
        }

        // Drop the trailing newline so the closing fence lands on its own line.
        var text = result.ToString();
        return text.EndsWith(nl) ? text[..(text.Length - 1)] : text;
    }

    private static string FormatWorkItemComment(WorkItemComment comment)
    {
        var metadata = comment.CreatedDate is { } created ? $"created {created:O}" : string.Empty;
        if (comment.ModifiedDate is { } modified
            && (comment.CreatedDate is null || modified > comment.CreatedDate.Value))
        {
            metadata = metadata.Length == 0
                ? $"modified {modified:O}"
                : $"{metadata}; modified {modified:O}";
        }

        var dateText = metadata.Length == 0 ? string.Empty : $" ({metadata})";
        return $"{PromptText.Clean(comment.Author)}{dateText}: {PromptText.Clean(comment.Text)}";
    }
}

/// <summary>Single trust boundary for PR-author-controlled text embedded in prompts (P2-29):
/// strips invisible/bidi/tag characters (<see cref="TextSanitizer.Sanitize"/>) and then the
/// prompt delimiter pair (<see cref="PromptBuilder.StripDelimiters"/>) so the boundary cannot
/// be forged from inside. Deliberately does NOT NFKC-normalize — diff/code bytes stay
/// faithful for anchoring (detectors that need the normalized view apply
/// <see cref="PipelineText.Preprocess"/> themselves; anchors resolve against raw file text).</summary>
public static class PromptText
{
    public static string Clean(string? text)
        => PromptBuilder.StripDelimiters(TextSanitizer.Sanitize(text));
}

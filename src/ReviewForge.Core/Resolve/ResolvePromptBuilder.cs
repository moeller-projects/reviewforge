using System.Security;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve;

public static class ResolvePromptBuilder
{
    // Linked work-item context is complete: fail visibly rather than omit fields or comments.
    private const int MaxRequestChars = 2_000;
    private const int MaxHistoryCharsPerThread = 4_000;
    private const int MaxTotalPromptChars = 64_000;
    private static readonly string TruncationMarker = ScribanTextTemplateRenderer.Default.Render("Prompts/resolve-truncation");

    public static string BuildTriagePrompt(IReadOnlyList<ResolvableComment> comments, IReadOnlyList<WorkItem> workItems,
        ITextTemplateRenderer? renderer = null)
    {
        renderer ??= ScribanTextTemplateRenderer.Default;
        var templates = renderer;
        var threads = string.Join("\n", comments.Select(comment => templates.Render("Prompts/resolve-thread", new
        {
            comment.ThreadId,
            Path = comment.Anchor?.FilePath,
            StartLine = comment.Anchor?.StartLine,
            EndLine = comment.Anchor?.EndLine,
            comment.RequesterName,
            comment.RequesterId,
            Request = Truncate(comment.RequestText, MaxRequestChars),
            History = Truncate(string.Join("\n", comment.History.Select(h => $"{h.AuthorName}: {h.Text}")), MaxHistoryCharsPerThread),
        })));
        return EnsureWithinLimit(renderer.Render("Prompts/resolve-triage-user", new
        {
            Nl = Environment.NewLine,
            Threads = SecurityElement.Escape(threads),
            WorkItems = EscapedWorkItems(workItems, renderer),
        }));
    }

    public static string BuildFixPrompt(IReadOnlyList<PlannedFix> fixes, IReadOnlyList<WorkItem> workItems,
        ITextTemplateRenderer? renderer = null)
    {
        renderer ??= ScribanTextTemplateRenderer.Default;
        var templates = renderer;
        var requests = string.Join("\n\n", fixes.Select(fix => templates.Render("Prompts/resolve-approved-request", new
        {
            fix.ThreadId,
            Path = fix.Anchor.FilePath,
            fix.Anchor.StartLine,
            fix.Anchor.EndLine,
            Request = Truncate(fix.RequestText, MaxRequestChars),
            Evidence = Truncate(fix.Evidence, MaxRequestChars),
        })));
        return EnsureWithinLimit(renderer.Render("Prompts/resolve-fix-user", new
        {
            Nl = Environment.NewLine,
            WritableFiles = string.Join(", ", fixes.SelectMany(f => f.CandidateFiles).Distinct(StringComparer.Ordinal)),
            Requests = SecurityElement.Escape(requests),
            WorkItems = EscapedWorkItems(workItems, renderer),
        }));
    }

    private static string? EscapedWorkItems(IReadOnlyList<WorkItem> workItems, ITextTemplateRenderer renderer)
        => SecurityElement.Escape(renderer.Render("Prompts/resolve-work-items", new
        {
            Nl = Environment.NewLine,
            WorkItems = workItems.Select(item => new
            {
                item.Id, item.Type, item.Title, item.State,
                Description = Present(item.Description),
                AcceptanceCriteria = Present(item.AcceptanceCriteria),
                ReproSteps = Present(item.ReproSteps),
                SystemInfo = Present(item.SystemInfo),
                Comments = item.Comments?.Select(FormatWorkItemComment).ToArray() ?? [],
            }).ToArray(),
        }));

    private static string Present(string? value) => string.IsNullOrWhiteSpace(value) ? string.Empty : value;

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
        return $"{comment.Author}{dateText}: {comment.Text}";
    }

    private static string EnsureWithinLimit(string prompt)
    {
        if (prompt.Length > MaxTotalPromptChars)
        {
            throw new InvalidOperationException(
                $"Resolve prompt is {prompt.Length} characters, exceeding the {MaxTotalPromptChars}-character limit; refusing to omit complete linked work-item context.");
        }

        return prompt;
    }

    private static string Truncate(string? value, int maxChars)
        => value is null || value.Length <= maxChars
            ? value ?? string.Empty
            : string.Concat(value.AsSpan(0, maxChars), TruncationMarker);
}

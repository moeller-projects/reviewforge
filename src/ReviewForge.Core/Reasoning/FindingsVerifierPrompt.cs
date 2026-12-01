using System.Text;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Prepares bounded, untrusted evidence for the tool-free findings verifier.</summary>
public static class FindingsVerifierPrompt
{
    public enum IssueVerdict { Confirmed, Rejected, InsufficientContext }

    public sealed record Verdict(IssueVerdict Issue, string Reason, bool SuggestionRejected = false);
    public sealed record SkippedCandidate(string? Key, string Reason);
    public sealed record BuildResult(string Text, IReadOnlySet<string?> SubmittedKeys, IReadOnlyList<SkippedCandidate> Skipped);

    // Despite the historical name, these instructions remain in the user message.
    public static string System => ScribanTextTemplateRenderer.Default.Render("Prompts/verify-findings-instructions");

    /// <summary>Includes each complete cleaned claim, suggestion and usable local slice or
    /// skips it with a reason. Submission identity comes from the manifest, never rendered text.</summary>
    public static BuildResult Build(
        IReadOnlyList<RichFinding> candidates,
        Func<FindingAnchor, string?> slice,
        int maxPromptChars,
        ITextTemplateRenderer? renderer = null)
    {
        renderer ??= ScribanTextTemplateRenderer.Default;
        var sb = new StringBuilder(maxPromptChars);
        var submitted = new HashSet<string?>(StringComparer.Ordinal);
        var skipped = new List<SkippedCandidate>();
        var header = renderer.Render("Prompts/verify-findings-header", new { Nl = Environment.NewLine });
        if (header.Length <= maxPromptChars) sb.Append(header);
        foreach (var finding in candidates)
        {
            var fileSlice = finding.Anchor is { } a ? PromptText.Clean(slice(a)) : null;
            if (string.IsNullOrWhiteSpace(fileSlice))
            {
                skipped.Add(new(finding.DedupeKey, "context-unavailable"));
                continue;
            }

            var anchor = finding.Anchor!;
            var section = renderer.Render("Prompts/verify-findings-candidate", new
            {
                Nl = Environment.NewLine,
                Key = PromptText.Clean(finding.DedupeKey),
                Rule = PromptText.Clean(finding.RuleId),
                Severity = PromptText.Clean(finding.Severity),
                Path = PromptText.Clean(anchor.FilePath),
                anchor.StartLine,
                anchor.EndLine,
                Claim = PromptText.Clean(finding.Description),
                HasSuggestion = !string.IsNullOrWhiteSpace(finding.Suggestion),
                Suggestion = PromptText.Clean(finding.Suggestion),
                FileSlice = fileSlice,
            });

            if (sb.Length + section.Length > maxPromptChars)
            {
                skipped.Add(new(finding.DedupeKey, "prompt-budget"));
                continue;
            }

            sb.Append(section);
            submitted.Add(finding.DedupeKey);
        }

        return new(sb.ToString(), submitted, skipped);
    }

    public static ChatMessage[] Messages(string prompt)
        => [new ChatMessage(ChatRole.User, WithIdentity(prompt))];

    public static ChatMessage[] RetryMessages(string prompt)
        =>
        [
            new ChatMessage(ChatRole.User, WithIdentity(prompt)),
            new ChatMessage(ChatRole.User, ScribanTextTemplateRenderer.Default.Render("Prompts/verify-findings-retry")),
        ];

    private static string WithIdentity(string prompt) => $"{System}{Environment.NewLine}{Environment.NewLine}{prompt}";
}

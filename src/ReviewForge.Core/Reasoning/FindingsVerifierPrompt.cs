using System.Text;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Prepares bounded, untrusted starting evidence for the read-only verification agent.</summary>
public static class FindingsVerifierPrompt
{
    public enum IssueVerdict { Confirmed, Rejected, InsufficientContext }

    public sealed record Verdict(IssueVerdict Issue, string Reason, bool SuggestionRejected = false,
        FindingLikelihood Likelihood = FindingLikelihood.Unknown, string? Trigger = null);
    public sealed record SkippedCandidate(string? Key, string Reason);
    public sealed record BuildResult(string Text, IReadOnlySet<string?> SubmittedKeys, IReadOnlyList<SkippedCandidate> Skipped);

    // Native verification sessions use these fixed instructions; PR data stays in the user prompt.
    public static string System => ScribanTextTemplateRenderer.Default.Render("Prompts/verify-findings-instructions")
        + Environment.NewLine + ScribanTextTemplateRenderer.Default.Render("Prompts/verify-findings-likelihood");

    /// <summary>Includes each complete cleaned claim, suggestion and usable local slice or
    /// skips it with a reason. Captured operator rule text is outside the untrusted boundary and
    /// counts against the same budget. Submission identity comes from the manifest, never rendered text.</summary>
    public static BuildResult Build(
        IReadOnlyList<RichFinding> candidates,
        Func<FindingAnchor, string?> slice,
        int maxPromptChars,
        ITextTemplateRenderer? renderer = null,
        RuleBook? ruleBook = null)
    {
        renderer ??= ScribanTextTemplateRenderer.Default;
        var sb = new StringBuilder(maxPromptChars);
        var submitted = new HashSet<string?>(StringComparer.Ordinal);
        var skipped = new List<SkippedCandidate>();
        var header = renderer.Render("Prompts/verify-findings-header", new { Nl = Environment.NewLine });
        if (header.Length <= maxPromptChars) sb.Append(header);
        foreach (var finding in candidates)
        {
            Rule? rule = null;
            if (ruleBook is not null && !ruleBook.TryGetRule(finding.RuleId, out rule))
            {
                skipped.Add(new(finding.DedupeKey, "rule-unavailable"));
                continue;
            }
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
                HasRule = rule is not null,
                TrustedRule = rule?.Id,
                RuleDescription = rule?.Description,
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

}

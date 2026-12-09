using System.Text.Json;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Reasoning;

/// <summary>
/// Parses the findings verifier's JSON reply. Extracts from the first '[' to the last ']'
/// and deserializes a small DTO; unknown keys are ignored (per-finding fail-open) and any
/// verdict must explicitly be "confirmed", "rejected" or "insufficient-context" (case-insensitive). Unknown or
/// missing verdicts are omitted, not treated as confirmation. Only an explicit suggestion
/// rejection permits removing that suggestion; missing or unknown suggestion verdicts keep it.
/// The verifier never edits titles, severities, or anchors.
/// </summary>
public static class VerdictParser
{
    /// <summary>Verdicts keyed by dedupe key; null when the response carries no parseable
    /// JSON array at all (the caller retries once, then fails open).</summary>
    public static IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var start = text.IndexOf('[');
        var end = text.LastIndexOf(']');
        if (start < 0 || end <= start)
        {
            return null;
        }

        Entry?[]? entries;
        try
        {
            entries = JsonSerializer.Deserialize<Entry?[]>(
                text.AsSpan(start, end - start + 1),
                new JsonSerializerOptions {PropertyNameCaseInsensitive = true});
        }
        catch (JsonException)
        {
            return null;
        }

        if (entries is null)
        {
            return null;
        }

        var verdicts = new Dictionary<string, FindingsVerifierPrompt.Verdict>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry is not {Key: {Length: > 0} key})
            {
                continue;
            }

            FindingsVerifierPrompt.IssueVerdict? issue = entry.Verdict?.ToLowerInvariant() switch
            {
                "confirmed" => FindingsVerifierPrompt.IssueVerdict.Confirmed,
                "rejected" => FindingsVerifierPrompt.IssueVerdict.Rejected,
                "insufficient-context" => FindingsVerifierPrompt.IssueVerdict.InsufficientContext,
                _ => null,
            };
            if (issue is null) continue;
            var likelihood = issue != FindingsVerifierPrompt.IssueVerdict.Rejected && entry.Likelihood.ValueKind == JsonValueKind.String
                ? entry.Likelihood.GetString()?.ToLowerInvariant() switch
                {
                    "expected" => FindingLikelihood.Expected,
                    "plausible" => FindingLikelihood.Plausible,
                    "theoretical" => FindingLikelihood.Theoretical,
                    _ => FindingLikelihood.Unknown,
                }
                : FindingLikelihood.Unknown;
            if (issue == FindingsVerifierPrompt.IssueVerdict.InsufficientContext && likelihood != FindingLikelihood.Theoretical)
                likelihood = FindingLikelihood.Unknown;
            var trigger = likelihood != FindingLikelihood.Unknown && entry.Trigger.ValueKind == JsonValueKind.String
                ? entry.Trigger.GetString() : null;
            verdicts[key] = new FindingsVerifierPrompt.Verdict(issue.Value, entry.Reason ?? string.Empty,
                string.Equals(entry.SuggestionVerdict, "rejected", StringComparison.OrdinalIgnoreCase),
                likelihood, trigger is { Length: > 300 } ? trigger[..300] : trigger);
        }

        return verdicts;
    }

    private sealed record Entry(string? Key, string? Verdict, string? Reason, string? SuggestionVerdict,
        JsonElement Likelihood, JsonElement Trigger);
}

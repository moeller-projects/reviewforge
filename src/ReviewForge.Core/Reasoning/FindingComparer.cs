using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Tool-free discussion comparison. Returns updated copies only after every assessment succeeds.</summary>
public sealed class FindingComparer(IChatClientFactory chatFactory, ITextTemplateRenderer renderer)
{
    private const int MaxCandidates = 100;
    private const int MaxPromptChars = 64_000;
    private const int MaxResponseChars = 16_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private static readonly JsonElement ResponseSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"key":{"type":"string"},
        "status":{"type":"string","enum":["NoMatch","Uncertain","Duplicate"]},
        "threadIds":{"type":"array","items":{"type":"integer"}},"reason":{"type":"string"}},
        "required":["key","status","threadIds","reason"],"additionalProperties":false}
        """);

    public async Task<IReadOnlyList<RichFinding>> CompareAsync(IReadOnlyList<RichFinding> candidates,
        IReadOnlyList<ReviewThread> threads, string head, CancellationToken ct,
        Action<TokenUsageDiagnostic>? usageRecorded = null)
    {
        ct.ThrowIfCancellationRequested();
        if (candidates.Count == 0) return [];
        if (candidates.Count > MaxCandidates || candidates.Any(f => string.IsNullOrWhiteSpace(f.DedupeKey)) ||
            candidates.Select(f => f.DedupeKey).Distinct(StringComparer.Ordinal).Count() != candidates.Count)
            throw new InvalidOperationException("Comparison candidates exceed the budget or have invalid keys.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var discussions = threads.Where(t => t.IsDecision || t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
            .Where(t => t.Comments.Any(c => !string.IsNullOrWhiteSpace(c.Text))).ToArray();
        var results = new Dictionary<string, FindingComparison>(StringComparer.Ordinal);
        if (discussions.Length == 0)
        {
            foreach (var finding in candidates)
                results.Add(finding.DedupeKey!, new(head, FindingComparisonStatus.NoMatch, [],
                    "No nonempty open or decision PR discussions.", DateTimeOffset.UtcNow));
        }
        else
        {
            var instructions = renderer.Render("Prompts/compare-findings");
            var discussionData = JsonSerializer.SerializeToElement(discussions.Select(t => new { t.Id, Status = t.Status.ToString(), t.Anchor, t.Comments }), JsonOptions);
            EnsurePromptBudget(discussionData.GetRawText(), instructions);
            var prompts = candidates.Select(f =>
            {
                var prompt = JsonSerializer.Serialize(new
                {
                    key = f.DedupeKey,
                    finding = new { f.RuleId, f.Title, f.Severity, f.Category, f.Description, f.Anchor, f.Snippet, f.Suggestion },
                    discussions = discussionData,
                }, JsonOptions);
                EnsurePromptBudget(prompt, instructions);
                return prompt;
            }).ToArray();
            // Factory clients are shared and owned by the factory, not this comparison.
            var client = chatFactory.Create(ChatTier.Fast);
            var options = chatFactory.CreateChatOptions(ChatTier.Fast);
            options.Instructions = instructions;
            options.Tools = null;
            options.ResponseFormat = ChatResponseFormat.ForJsonSchema(ResponseSchema, "finding_comparison");
            var ids = discussions.Select(t => t.Id).ToHashSet();
            for (var i = 0; i < candidates.Count; i++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, prompts[i])], options, timeout.Token)
                    .WaitAsync(timeout.Token).ConfigureAwait(false);
                usageRecorded?.Invoke(TokenUsageDiagnostic.From(response.Usage));
                var key = candidates[i].DedupeKey!;
                results.Add(key, Parse(response.Text, key, ids, head));
            }
        }
        timeout.Token.ThrowIfCancellationRequested();
        return candidates.Select(f => f with { Comparison = results[f.DedupeKey!] }).ToArray();
    }

    private static void EnsurePromptBudget(string text, string instructions)
    {
        if ((long)text.Length + instructions.Length > MaxPromptChars)
            throw new InvalidOperationException("Comparison exceeds the prompt budget; discussions cannot be omitted.");
    }

    private static FindingComparison Parse(string text, string key, HashSet<int> allowedIds, string head)
    {
        try
        {
            if (text.Length > MaxResponseChars) throw new FormatException("Comparison response exceeds the budget.");
            var verdict = JsonSerializer.Deserialize<Verdict>(text, JsonOptions);
            if (verdict is null || verdict.Key != key ||
                !Enum.TryParse<FindingComparisonStatus>(verdict.Status, out var status) ||
                !Enum.IsDefined(status) || status.ToString() != verdict.Status ||
                verdict.ThreadIds is not { } ids || ids.Any(id => !allowedIds.Contains(id)) ||
                ids.Distinct().Count() != ids.Length ||
                (status == FindingComparisonStatus.NoMatch ? ids.Length != 0 : ids.Length == 0) ||
                string.IsNullOrWhiteSpace(verdict.Reason) || verdict.Reason.Length > 2000)
                throw new FormatException("Invalid comparison key, status, thread references or rationale.");
            return new(head, status, ids, verdict.Reason, DateTimeOffset.UtcNow);
        }
        catch (JsonException ex) { throw new FormatException("Malformed finding comparison response.", ex); }
    }

    private sealed record Verdict
    {
        public required string Key { get; init; }
        public required string Status { get; init; }
        public required int[] ThreadIds { get; init; }
        public required string Reason { get; init; }
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Compares findings with fresh open discussion, without tools or publication side effects.
/// Oversized input fails visibly; no discussion is truncated or silently excluded.</summary>
public sealed class CompareFindingsStage(IPullRequestSource source, IChatClientFactory chatFactory,
    ITextTemplateRenderer renderer, IFindingDuplicateStore store) : IReviewStage
{
    private const int MaxCandidates = 100;
    private const int MaxPromptChars = 64_000;
    private const int MaxResponseChars = 16_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonElement ResponseSchema = JsonSerializer.Deserialize<JsonElement>("""
        {"type":"object","properties":{"assessments":{"type":"array","minItems":1,"maxItems":1,
        "items":{"type":"object","properties":{"findingId":{"type":"string"},
        "status":{"type":"string","enum":["NoMatch","Uncertain","Duplicate"]},
        "threadIds":{"type":"array","items":{"type":"integer"}},"reason":{"type":"string"}},
        "required":["findingId","status","threadIds","reason"],"additionalProperties":false}}},
        "required":["assessments"],"additionalProperties":false}
        """);

    public string Name => "compare-findings";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ctx.DuplicateCandidates is null)
        {
            var observations = ctx.SnapshotFindingObservations();
            ctx.DuplicateCandidates = ctx.Validation.AcceptedFindings.Select(f =>
            {
                var key = f.DedupeKey ?? throw new InvalidOperationException("Comparison requires finding keys.");
                return new FindingComparisonCandidate(observations.First(o => o.DedupeKey == key).Id.ToString("N"), f);
            }).ToArray();
        }
        var candidates = ctx.DuplicateCandidates;
        ctx.DuplicateAssessments = [];
        if (candidates.Count == 0) return;
        if (candidates.Count > MaxCandidates || candidates.Any(c => string.IsNullOrWhiteSpace(c.FindingId)) ||
            candidates.Select(c => c.FindingId).Distinct(StringComparer.Ordinal).Count() != candidates.Count)
            throw new InvalidOperationException("Comparison candidates exceed the budget or have invalid identities.");

        var head = ctx.RequirePullRequest().SourceCommitSha;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var currentThreads = await source.GetThreadsAsync(ctx.Pr, timeout.Token).ConfigureAwait(false);
        ctx.Fetch = ctx.Fetch with { Threads = currentThreads };
        var openThreads = currentThreads.Where(t => t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending).ToArray();
        var threads = openThreads.Where(t => t.Comments.Any(c => !string.IsNullOrWhiteSpace(c.Text))).ToArray();
        var results = new List<FindingDuplicateAssessment>();
        var modelCandidates = new List<FindingComparisonCandidate>();
        foreach (var candidate in candidates)
        {
            var exact = openThreads.Where(t => candidate.Finding.DedupeKey is { Length: > 0 } key && t.DedupeKey == key)
                .Select(t => t.Id).Distinct().ToArray();
            if (exact.Length > 0)
                results.Add(new(ctx.RunId, candidate.FindingId, head, FindingDuplicateStatus.Duplicate, exact,
                    "Exact finding dedupe key already exists in open PR discussion.", DateTimeOffset.UtcNow));
            else if (threads.Length == 0)
                results.Add(new(ctx.RunId, candidate.FindingId, head, FindingDuplicateStatus.NoMatch, [],
                    "No nonempty active or pending PR discussions.", DateTimeOffset.UtcNow));
            else modelCandidates.Add(candidate);
        }
        if (modelCandidates.Count > 0)
        {
            // One candidate per batch bounds response size and model calls, retaining every open discussion.
            var discussions = JsonSerializer.Serialize(threads.Select(t => new { t.Id, t.Status, t.Anchor, t.Comments }));
            EnsurePromptBudget(discussions);
            var prompts = modelCandidates.Select(c =>
            {
                var prompt = renderer.Render("Prompts/compare-findings", new
                {
                    Candidate = JsonSerializer.Serialize(new { c.FindingId, c.Finding.RuleId, c.Finding.Title,
                        c.Finding.Severity, c.Finding.Category, c.Finding.Description, c.Finding.Anchor, c.Finding.Snippet, c.Finding.Suggestion }),
                    Discussions = discussions
                });
                EnsurePromptBudget(prompt);
                return prompt;
            }).ToArray();
            using var client = chatFactory.Create(ChatTier.Fast);
            var options = chatFactory.CreateChatOptions(ChatTier.Fast);
            options.Tools = null;
            options.ResponseFormat = ChatResponseFormat.ForJsonSchema(ResponseSchema, "finding_comparison");
            var threadIds = threads.Select(t => t.Id).ToHashSet();
            for (var i = 0; i < modelCandidates.Count; i++)
            {
                timeout.Token.ThrowIfCancellationRequested();
                List<ChatMessage> history = [new(ChatRole.User, prompts[i])];
                var startedAt = DateTimeOffset.UtcNow;
                var incomplete = true;
                TokenUsageDiagnostic? usage = null;
                try
                {
                    var response = await client.GetResponseAsync(history, options, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
                    history.AddRange(response.Messages);
                    usage = TokenUsageDiagnostic.From(response.Usage);
                    if (usage is not null) ctx.RecordUsage("CompareFindings", usage);
                    results.Add(Parse(response.Text, modelCandidates[i].FindingId, threadIds, ctx.RunId, head));
                    incomplete = false;
                }
                finally
                {
                    ctx.Transcript?.Retain("CompareFindings", "fast", $"batch-{i + 1}", startedAt,
                        DateTimeOffset.UtcNow, incomplete, history, usage, directChat: true);
                }
            }
        }
        timeout.Token.ThrowIfCancellationRequested();
        await store.SaveAssessmentsAsync(results, timeout.Token).ConfigureAwait(false);
        ctx.DuplicateAssessments = results;
    }

    private static void EnsurePromptBudget(string text)
    {
        if (text.Length > MaxPromptChars)
            throw new InvalidOperationException("Finding comparison exceeds the prompt budget; discussions cannot be omitted.");
    }

    private static FindingDuplicateAssessment Parse(string text, string findingId, HashSet<int> threadIds, Guid runId, string head)
    {
        try
        {
            if (text.Length > MaxResponseChars) throw new FormatException("Comparison response exceeds the budget.");
            var envelope = JsonSerializer.Deserialize<ResponseEnvelope>(text, JsonOptions);
            if (envelope?.Assessments is not { Length: 1 } assessments || assessments[0] is not { } verdict ||
                verdict.FindingId != findingId ||
                !Enum.TryParse<FindingDuplicateStatus>(verdict.Status, out var status) ||
                status.ToString() != verdict.Status || !Enum.IsDefined(status) ||
                verdict.ThreadIds is not { } references || references.Any(id => !threadIds.Contains(id)) ||
                references.Distinct().Count() != references.Length ||
                (status == FindingDuplicateStatus.NoMatch ? references.Length != 0 : references.Length == 0) ||
                string.IsNullOrWhiteSpace(verdict.Reason) || verdict.Reason.Length > 2000)
                throw new FormatException("Invalid finding comparison membership, status, references or rationale.");
            return new(runId, findingId, head, status, references, verdict.Reason, DateTimeOffset.UtcNow);
        }
        catch (JsonException ex) { throw new FormatException("Malformed finding comparison response.", ex); }
    }

    private sealed record ResponseEnvelope
    {
        public required Verdict[] Assessments { get; init; }
    }

    private sealed record Verdict
    {
        public required string FindingId { get; init; }
        public required string Status { get; init; }
        public required int[] ThreadIds { get; init; }
        public required string Reason { get; init; }
    }
}

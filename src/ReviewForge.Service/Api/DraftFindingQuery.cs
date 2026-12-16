using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>Read-only draft projection and status explanations, including not-yet-persisted runs.</summary>
internal sealed class DraftFindingQuery(IFindingStore store, RunSubmissionService runs)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<DraftFindingsResult> GetFindingsAsync(Guid runId, CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
            return new(false, await MissingRunErrorAsync(runId, ct).ConfigureAwait(false), null, []);
        if (!string.Equals(run.Pipeline, RunKind.ReviewDraft.ToString(), StringComparison.Ordinal))
            return new(false, "run is not a review draft", null, []);
        if (run.CompletedAt is null)
            return new(false, await IncompleteRunErrorAsync(runId, ct).ConfigureAwait(false), run.HeadSha, []);
        if (!run.Success)
            return new(false, "review draft failed", run.HeadSha, []);

        var findings = new List<DraftFindingResult>();
        foreach (var resolved in FindingDecisionService.ResolveFindings(run).Where(f => f.PublicationEligible))
        {
            var row = resolved.AcceptedFinding!;
            var finding = JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
                          ?? throw new InvalidOperationException($"stored finding {row.DedupeKey} is invalid");
            findings.Add(new DraftFindingResult(
                row.DedupeKey, finding.RuleId, finding.Title, finding.Severity, finding.Category,
                finding.Description, finding.Snippet, finding.Suggestion, finding.Anchor,
                finding.AnchorDowngraded, row.Published, row.ThreadId,
                resolved.Observation?.Verification, resolved.Observation?.VerificationExplanation)
                {
                    Comparison = resolved.Observation?.Comparison ?? finding.Comparison,
                    Likelihood = resolved.Observation?.Likelihood ?? FindingLikelihood.Unknown,
                    Trigger = resolved.Observation?.Trigger,
                });
        }

        return new(true, null, run.HeadSha, findings);
    }

    internal async Task<string> MissingRunErrorAsync(Guid runId, CancellationToken ct)
    {
        var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
        if (status is null)
            return "unknown run id";
        if (status.Kind != RunKind.ReviewDraft)
            return "run is not a review draft";
        return status.State switch
        {
            RunState.Queued or RunState.Running => "review draft is still running",
            RunState.Failed => "review draft failed",
            RunState.Skipped => "review draft was skipped by the gate",
            _ => "review draft findings are not available",
        };
    }

    internal async Task<string> IncompleteRunErrorAsync(Guid runId, CancellationToken ct)
    {
        var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
        return status?.State switch
        {
            RunState.Failed => "review draft failed",
            RunState.Skipped => "review draft was skipped by the gate",
            _ => "review draft is still running",
        };
    }
}

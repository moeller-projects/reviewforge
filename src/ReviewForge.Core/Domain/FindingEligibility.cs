using System.ComponentModel.DataAnnotations;
using System.Text.Json;

namespace ReviewForge.Core.Domain;

/// <summary>Pure authorization for new publication. Historical attempted output reconciles separately.</summary>
public static class FindingEligibility
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RichFinding? ReadPayload(string? json)
    {
        if (json is null) return null;
        RichFinding? finding;
        try { finding = JsonSerializer.Deserialize<RichFinding>(json, JsonOptions); }
        catch (JsonException) { return null; }
        if (finding is null || !Validator.TryValidateObject(finding, new ValidationContext(finding),
                new List<ValidationResult>(), validateAllProperties: true)) return null;
        if (finding.Anchor is { } anchor)
        {
            if (!Validator.TryValidateObject(anchor, new ValidationContext(anchor), new List<ValidationResult>(), validateAllProperties: true) ||
                anchor.EndLine < anchor.StartLine) return null;
        }
        else if (finding.AnchorDowngraded) return null;
        return finding;
    }

    public static bool CanApprove(ReviewRun run, string findingId, DecisionOrigin origin)
    {
        if (origin is not (DecisionOrigin.Human or DecisionOrigin.Policy) || run.Id == Guid.Empty || string.IsNullOrWhiteSpace(run.HeadSha)) return false;
        var matches = run.FindingObservations?.Where(o => o.Id.ToString("N") == findingId).ToArray();
        if (matches is not { Length: 1 }) return false;
        var observation = matches[0];
        if (observation.Id == Guid.Empty || observation.PreviouslyKnown || string.IsNullOrWhiteSpace(observation.DedupeKey) ||
            observation.Validation != FindingValidationStatus.Accepted || observation.ValidationProvenance != "anchor-diff-validation" ||
            string.IsNullOrWhiteSpace(observation.ValidationReason) || string.IsNullOrWhiteSpace(observation.VerificationReason) ||
            run.FindingObservations!.Count(o => !o.PreviouslyKnown && o.DedupeKey == observation.DedupeKey) != 1) return false;
        var rows = run.Findings.Where(f => f.DedupeKey == observation.DedupeKey).ToArray();
        if (rows is not { Length: 1 } || rows[0].DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal)) return false;
        var payload = ReadPayload(rows[0].FindingJson);
        var candidate = ReadPayload(observation.FindingJson);
        // Fix output belongs to the bounded fix workflow, not plain finding approval.
        if (payload is null || candidate is null || payload.AppliedFix is not null || candidate.AppliedFix is not null ||
            observation.ValidatedLocation is not { Anchor: not null } location ||
            payload.Anchor != location.Anchor || payload.AnchorDowngraded != location.AnchorDowngraded ||
            location.AnchorDowngraded != (observation.ValidationReason == "weak-snippet-general-only") ||
            payload.DedupeKey != observation.DedupeKey || candidate.DedupeKey != observation.DedupeKey ||
            payload.RuleId != candidate.RuleId || payload.Title != candidate.Title || payload.Severity != candidate.Severity ||
            payload.Category != candidate.Category || payload.Description != candidate.Description || payload.Snippet != candidate.Snippet ||
            payload.Suggestion is not null && payload.Suggestion != candidate.Suggestion) return false;
        var model = observation.Origin == CandidateOrigin.Model && observation.AnalyzerId is null;
        var analyzer = observation.IsRecognizedAnalyzer;
        return observation.Verification switch
        {
            FindingVerificationStatus.Confirmed => (model || analyzer) && observation.VerificationProvenance == "read-only-verifier/fast",
            FindingVerificationStatus.Deterministic => analyzer && observation.VerificationProvenance == FindingObservation.HomoglyphAnalyzerId && observation.VerificationReason == "deterministic-rule",
            FindingVerificationStatus.Unverified => model && origin == DecisionOrigin.Human &&
                (observation.VerificationProvenance, observation.VerificationReason) is
                    ("none", "not-run") or
                    ("verification-policy", "disabled" or "trivial-diff" or "finding-cap" or "context-unavailable" or "prompt-budget" or "strict-verification-abort") or
                    ("read-only-verifier/fast", "insufficient-context" or "missing-verdict"),
            _ => false,
        };
    }

    public static bool CanPublish(ReviewRun run, string findingId, FindingDecision? decision)
        => decision is not null && decision.RunId == run.Id && decision.FindingId == findingId && decision.HeadSha == run.HeadSha &&
           decision.State == FindingDecisionState.Approved &&
           (decision.Origin == DecisionOrigin.Human && decision.Actor is "header-key" or "dashboard-session" ||
            decision.Origin == DecisionOrigin.Policy && decision.Actor == "policy:auto") &&
           CanApprove(run, findingId, decision.Origin);

    public static void ValidateAppend(ReviewRun run, FindingDecision decision, long expectedVersion)
    {
        if (decision.RunId != run.Id || decision.HeadSha != run.HeadSha ||
            !(run.FindingObservations is null
                ? run.Findings.Any(f => f.DedupeKey == decision.FindingId && f.FindingJson is not null &&
                    !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))
                : run.FindingObservations.Any(o => o.Id.ToString("N") == decision.FindingId)))
            throw new ArgumentException("Decision candidate or revision does not match the stored run.", nameof(decision));
        if (decision.Origin == DecisionOrigin.Policy && (run.Pipeline != nameof(RunKind.Review) || expectedVersion != 0 || !CanApprove(run, decision.FindingId, DecisionOrigin.Policy)))
            throw new ArgumentException("Policy requires an eligible initial approval.", nameof(decision));
    }
}

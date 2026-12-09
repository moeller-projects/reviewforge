using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FindingEligibilityTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static RichFinding Finding() => new()
    {
        RuleId = "homoglyph/mixed-script", Title = "Issue", Severity = "high", Category = "security",
        Description = "Evidence", Snippet = "code", DedupeKey = "key", Anchor = new("code.cs", 1, 1),
    };

    private static ReviewRun Run(FindingObservation observation, RichFinding finding) => new(Guid.NewGuid(), new("o", "p", "r", 1),
        "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
        [new("key", finding.RuleId, finding.Severity, finding.Title, "code.cs", 1, null,
            FindingJson: JsonSerializer.Serialize(finding, JsonOptions))], FindingObservations: [observation]);

    [Fact]
    public void Complete_status_candidate_decision_matrix_is_fail_closed_for_both_request_kinds()
    {
        foreach (var kind in new[] { RunKind.Review, RunKind.ReviewDraft })
        foreach (var status in Enum.GetValues<FindingVerificationStatus>())
        foreach (var candidateOrigin in Enum.GetValues<CandidateOrigin>())
        foreach (var decisionOrigin in Enum.GetValues<DecisionOrigin>())
        foreach (var state in Enum.GetValues<FindingDecisionState>())
        {
            var finding = Finding();
            var observation = FindingEvidence.Model(finding, status) with
            {
                Origin = candidateOrigin,
                AnalyzerId = candidateOrigin == CandidateOrigin.Analyzer ? FindingObservation.HomoglyphAnalyzerId : null,
                VerificationReason = status == FindingVerificationStatus.Deterministic ? "deterministic-rule" :
                    status == FindingVerificationStatus.Unverified ? "disabled" : "evidence",
                VerificationProvenance = status == FindingVerificationStatus.Deterministic ? FindingObservation.HomoglyphAnalyzerId :
                    status == FindingVerificationStatus.Unverified ? "verification-policy" : "read-only-verifier/fast",
            };
            var run = Run(observation, finding) with { Pipeline = kind.ToString() };
            var id = observation.Id.ToString("N");
            var expected = state == FindingDecisionState.Approved && (decisionOrigin == DecisionOrigin.Human || decisionOrigin == DecisionOrigin.Policy) &&
                (status == FindingVerificationStatus.Confirmed && candidateOrigin != CandidateOrigin.Unknown ||
                 status == FindingVerificationStatus.Deterministic && candidateOrigin == CandidateOrigin.Analyzer ||
                 status == FindingVerificationStatus.Unverified && candidateOrigin == CandidateOrigin.Model && decisionOrigin == DecisionOrigin.Human);
            // Non-Approved policy events cannot be constructed, even with a human-looking actor.
            if (decisionOrigin == DecisionOrigin.Policy && state != FindingDecisionState.Approved) continue;
            var decision = FindingDecision.Restore(run.Id, id, run.HeadSha, state, "reason",
                decisionOrigin == DecisionOrigin.Policy ? "policy:auto" : "header-key", DateTimeOffset.UtcNow, 1, decisionOrigin);
            Assert.Equal(expected, FindingEligibility.CanPublish(run, id, decision));
            Assert.False(FindingEligibility.CanPublish(run, id, null));
        }
    }

    [Fact]
    public void Missing_unknown_contradictory_and_unbound_evidence_never_authorizes_new_output()
    {
        var finding = Finding();
        var observation = FindingEvidence.Model(finding);
        var run = Run(observation, finding);
        var id = observation.Id.ToString("N");
        var decision = FindingDecision.Record(run.Id, id, "head", FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(FindingEligibility.CanPublish(run, id, decision));
        var invalid = new[]
        {
            observation with { ValidatedLocation = null },
            observation with { ValidatedLocation = new(null!, false) },
            observation with { ValidatedLocation = new(new("other.cs", 1, 1), false) },
            observation with { ValidationReason = "weak-snippet-general-only" },
            observation with { Origin = CandidateOrigin.Unknown }, observation with { Origin = (CandidateOrigin)99 },
            observation with { AnalyzerId = "homoglyph-analyzer" }, observation with { VerificationProvenance = "deterministic-rule" },
            observation with { Verification = (FindingVerificationStatus)99 }, observation with { Validation = (FindingValidationStatus)99 },
            observation with { Validation = FindingValidationStatus.NotRun }, observation with { ValidationProvenance = "claimed-by-model" },
            observation with { PreviouslyKnown = true }, observation with { DedupeKey = "other" }, observation with { FindingJson = "{}" },
            observation with { Origin = CandidateOrigin.Analyzer, AnalyzerId = "unknown-analyzer", Verification = FindingVerificationStatus.Deterministic },
        };
        foreach (var item in invalid)
            Assert.False(FindingEligibility.CanPublish(run with { FindingObservations = [item] }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { FindingObservations = null }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { FindingObservations = [observation, observation] }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { Findings = [] }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { Findings = [run.Findings[0] with { FindingJson = "not-json" }] }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { HeadSha = "new" }, id, decision));
        Assert.False(FindingEligibility.CanPublish(run with { Id = Guid.NewGuid() }, id, decision));
        Assert.Null(FindingEligibility.ReadPayload(null));
        Assert.Null(FindingEligibility.ReadPayload("null"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Plain_publication_cannot_use_applied_fix_metadata(bool candidateAlsoContainsFix, bool committed)
    {
        var finding = Finding();
        var observation = FindingEvidence.Model(finding);
        var run = Run(observation, finding);
        var id = observation.Id.ToString("N");
        var approval = FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Approved,
            null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(FindingEligibility.CanPublish(run, id, approval));
        var modified = finding with
        {
            AppliedFix = new AppliedFix("different-key", new("other.cs", 900, 900, "different replacement", "different rationale"))
            {
                CommitSha = committed ? "different-commit" : null,
                CommitSubject = committed ? "different subject" : null,
            },
        };
        run = run with { Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(modified, JsonOptions) }] };
        if (candidateAlsoContainsFix)
            run = run with { FindingObservations = [observation with { FindingJson = JsonSerializer.Serialize(modified, JsonOptions) }] };

        Assert.False(FindingEligibility.CanApprove(run, id, DecisionOrigin.Human));
        Assert.False(FindingEligibility.CanApprove(run, id, DecisionOrigin.Policy));
        Assert.False(FindingEligibility.CanPublish(run, id, approval));
    }

    public static IEnumerable<object?[]> LocationSubstitutions()
    {
        yield return [new FindingAnchor("other.cs", 900, 900), false];
        yield return [new FindingAnchor("code.cs", 2, 2), false];
        yield return [null, false];
        yield return [new FindingAnchor("code.cs", 0, 1), false];
        yield return [new FindingAnchor("code.cs", -1, 1), false];
        yield return [new FindingAnchor("code.cs", 2, 1), false];
        yield return [new FindingAnchor("", 1, 1), false];
        yield return [new FindingAnchor(" ", 1, 1), false];
        yield return [new FindingAnchor("code.cs", 1, 1), true];
    }

    [Theory]
    [MemberData(nameof(LocationSubstitutions))]
    public void Accepted_payload_cannot_substitute_validated_location(FindingAnchor? anchor, bool downgraded)
    {
        var finding = Finding();
        var observation = FindingEvidence.Model(finding);
        var run = Run(observation, finding);
        var id = observation.Id.ToString("N");
        var decision = FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(FindingEligibility.CanPublish(run, id, decision));
        var substituted = finding with { Anchor = anchor, AnchorDowngraded = downgraded };
        run = run with { Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(substituted, JsonOptions) }] };
        Assert.False(FindingEligibility.CanApprove(run, id, DecisionOrigin.Human));
        Assert.False(FindingEligibility.CanPublish(run, id, decision));
    }

    [Fact]
    public void Accepted_payload_cannot_clear_validated_downgrade()
    {
        var finding = Finding() with { AnchorDowngraded = true };
        var observation = FindingEvidence.Model(finding);
        var run = Run(observation, finding);
        var id = observation.Id.ToString("N");
        Assert.True(FindingEligibility.CanApprove(run, id, DecisionOrigin.Human));
        var cleared = finding with { AnchorDowngraded = false };
        Assert.False(FindingEligibility.CanApprove(run with { Findings = [run.Findings[0] with
            { FindingJson = JsonSerializer.Serialize(cleared, JsonOptions) }] }, id, DecisionOrigin.Human));
    }

    [Fact]
    public void Legacy_missing_location_and_same_key_other_observation_cannot_supply_authority()
    {
        var finding = Finding();
        var observation = FindingEvidence.Model(finding);
        var json = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(observation, JsonOptions))!;
        json.AsObject().Remove("validatedLocation");
        var legacy = json.Deserialize<FindingObservation>(JsonOptions)!;
        Assert.Null(legacy.ValidatedLocation);
        var run = Run(legacy, finding);
        var id = legacy.Id.ToString("N");
        var human = FindingDecision.Record(run.Id, id, "head", FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.False(FindingEligibility.CanPublish(run, id, human));
        Assert.False(FindingEligibility.CanApprove(run, id, DecisionOrigin.Policy));
        Assert.False(FindingEligibility.CanPublish(run with { FindingObservations = [legacy, observation with { Id = Guid.NewGuid(), PreviouslyKnown = true }] }, id, human));
        Assert.Null(FindingEvidence.Model(finding with { Anchor = null }).ValidatedLocation);
        foreach (var anchor in new FindingAnchor[] { new("", 1, 1), new(" ", 1, 1), new("code.cs", 0, 1), new("code.cs", -1, 1), new("code.cs", 2, 1) })
        {
            var malformed = finding with { Anchor = anchor };
            Assert.Null(FindingEvidence.Model(malformed).ValidatedLocation);
            Assert.Null(FindingEligibility.ReadPayload(JsonSerializer.Serialize(malformed, JsonOptions)));
        }
        Assert.Null(FindingEligibility.ReadPayload(JsonSerializer.Serialize(finding with { Anchor = null, AnchorDowngraded = true }, JsonOptions)));
    }

    [Fact]
    public void Policy_is_initial_eligible_approval_only_and_cannot_impersonate_human()
    {
        var finding = Finding();
        var observation = FindingEvidence.Model(finding, FindingVerificationStatus.Unverified);
        var run = Run(observation, finding);
        var id = observation.Id.ToString("N");
        var policy = FindingDecision.PolicyApproval(run.Id, id, run.HeadSha, DateTimeOffset.UtcNow);
        Assert.False(FindingEligibility.CanPublish(run, id, policy));
        Assert.Throws<ArgumentException>(() => FindingEligibility.ValidateAppend(run, policy, 0));
        Assert.Throws<ArgumentException>(() => FindingEligibility.ValidateAppend(run, policy, 1));
        Assert.Throws<ArgumentException>(() => FindingDecision.Restore(run.Id, id, "head", FindingDecisionState.Approved, null,
            "header-key", DateTimeOffset.UtcNow, 1, DecisionOrigin.Policy));
        Assert.Throws<ArgumentException>(() => FindingDecision.Record(run.Id, id, "head", FindingDecisionState.Approved, null,
            "policy:auto", DateTimeOffset.UtcNow, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FindingDecision.Restore(run.Id, id, "head", FindingDecisionState.Approved,
            null, "header-key", DateTimeOffset.UtcNow, 1, (DecisionOrigin)99));
        Assert.Equal(DecisionOrigin.Unknown, FindingDecision.Restore(run.Id, id, "head", FindingDecisionState.Approved,
            null, "header-key", DateTimeOffset.UtcNow, 1).Origin);
    }
}

using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingTrustTests
{
    private static ReviewRun Run(FindingVerificationStatus status)
    {
        var finding = new RichFinding { DedupeKey = "key", RuleId = "homoglyph/test", Title = "Issue", Severity = "high",
            Category = "security", Description = "Evidence", Snippet = "code", Anchor = new("code.cs", 1, 1) };
        var observation = FindingEvidence.Model(finding, status);
        return new(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new("key", finding.RuleId, finding.Severity, finding.Title, "code.cs", 1, null,
                FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            Pipeline: "ReviewDraft", FindingObservations: [observation]);
    }

    [Theory]
    [InlineData("policy:auto")]
    [InlineData("policy:other")]
    [InlineData("unknown")]
    public async Task Single_and_batch_explicit_approval_reject_automation_actor(string actor)
    {
        var run = Run(FindingVerificationStatus.Confirmed);
        var id = run.FindingObservations![0].Id.ToString("N");
        var store = new FakeFindingStore();
        store.Runs.Add(run);
        var service = new FindingDecisionService(store, store, TimeProvider.System, new InFlightClaims());
        Assert.Equal(FindingDecisionStatus.InvalidDecision, (await service.DecideAsync(run.Id, id, "head",
            FindingDecisionState.Approved, null, actor, 0, TestContext.Current.CancellationToken)).Status);
        Assert.Equal("invalid-actor", (await service.DecideBatchAsync(run.Id,
            new("head", [new(id, 0, FindingDecisionState.Approved, null)]), actor, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Empty(await store.GetFindingDecisionsAsync(run.Id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void External_decision_requests_cannot_supply_actor_or_origin()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SetFindingDecisionRequest>(
            """{"findingId":"id","headSha":"head","state":1,"expectedVersion":0,"origin":1}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchFindingDecisionRequest>(
            """{"headSha":"head","actor":"policy:auto","selections":[]}""", options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<BatchFindingDecisionRequest>(
            """{"headSha":"head","selections":[{"findingId":"id","state":1,"expectedVersion":0,"origin":1}]}""", options));
    }

    [Fact]
    public async Task Internal_policy_path_requires_claim_head_technical_evidence_and_no_prior_decision()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Run(FindingVerificationStatus.Confirmed) with { Pipeline = nameof(RunKind.Review) };
        var id = run.FindingObservations![0].Id.ToString("N");
        var store = new FakeFindingStore();
        store.Runs.Add(run);
        var claims = new InFlightClaims();
        var service = new FindingDecisionService(store, store, TimeProvider.System, claims);
        var claim = Guid.NewGuid();
        Assert.Equal(FindingDecisionStatus.RunNotFound, (await service.ApprovePolicyAsync(Guid.NewGuid(), id, "head", claim, ct)).Status);
        Assert.Equal(FindingDecisionStatus.Conflict, (await service.ApprovePolicyAsync(run.Id, id, "head", claim, ct)).Status);
        Assert.True(claims.TryClaim(run.Pr, claim, out _));
        Assert.Equal(FindingDecisionStatus.RevisionMismatch, (await service.ApprovePolicyAsync(run.Id, id, "other", claim, ct)).Status);
        store.Runs[0] = run with { FindingObservations = [run.FindingObservations[0] with { Verification = FindingVerificationStatus.Unverified }] };
        Assert.Equal(FindingDecisionStatus.InvalidDecision, (await service.ApprovePolicyAsync(run.Id, id, "head", claim, ct)).Status);
        Assert.Empty(await store.GetFindingDecisionsAsync(run.Id, ct));
        store.Runs[0] = run;
        var saved = await service.ApprovePolicyAsync(run.Id, id, "head", claim, ct);
        Assert.Equal(FindingDecisionStatus.Saved, saved.Status);
        Assert.Equal(DecisionOrigin.Policy, saved.Decision!.Origin);
        Assert.Equal("policy:auto", saved.Decision.Actor);
        Assert.Equal(FindingDecisionStatus.Conflict, (await service.ApprovePolicyAsync(run.Id, id, "head", claim, ct)).Status);
        Assert.True(await store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, "head", FindingDecisionState.Rejected,
            "not useful", "header-key", DateTimeOffset.UtcNow, 2), 1, ct));
        Assert.Equal(FindingDecisionStatus.Conflict, (await service.ApprovePolicyAsync(run.Id, id, "head", claim, ct)).Status);
        Assert.Equal(FindingDecisionState.Rejected, (await store.GetFindingDecisionsAsync(run.Id, ct)).Single().State);
    }
}

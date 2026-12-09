using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

public sealed partial class FindingDecisionService
{
    /// <summary>Internal automation path; caller must already own the PR claim. Never impersonates explicit approval.</summary>
    internal async Task<FindingDecisionResult> ApprovePolicyAsync(Guid runId, string findingId, string headSha,
        Guid callerClaimId, CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null) return new(FindingDecisionStatus.RunNotFound);
        if (!claims.IsHeldBy(run.Pr, callerClaimId)) return new(FindingDecisionStatus.Conflict);
        if (run.Pipeline != nameof(RunKind.Review)) return new(FindingDecisionStatus.RunNotEditable);
        if (run.HeadSha != headSha) return new(FindingDecisionStatus.RevisionMismatch);
        if (!FindingEligibility.CanApprove(run, findingId, DecisionOrigin.Policy)) return new(FindingDecisionStatus.InvalidDecision);
        var decision = FindingDecision.PolicyApproval(runId, findingId, headSha, clock.GetUtcNow());
        if (!claims.IsHeldBy(run.Pr, callerClaimId)) return new(FindingDecisionStatus.Conflict);
        return await decisions.TryAppendFindingDecisionAsync(decision, 0, ct).ConfigureAwait(false)
            ? new(FindingDecisionStatus.Saved, decision.Version, decision)
            : new(FindingDecisionStatus.Conflict);
    }
}

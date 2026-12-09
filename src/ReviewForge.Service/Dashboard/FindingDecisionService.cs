using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

public enum FindingDecisionStatus { Saved, Conflict, RunNotFound, RunNotEditable, FindingNotFound, RevisionMismatch, InvalidDecision }

public sealed record FindingDecisionResult(FindingDecisionStatus Status, long CurrentVersion = 0, FindingDecision? Decision = null);

/// <summary>Run-local UI identity and its independent technical publication eligibility.
/// A human decision must never be used to override this eligibility.</summary>
public sealed record ResolvedDecisionFinding(string Id, FindingObservation? Observation, StoredFinding? AcceptedFinding, ReviewRun Run)
{
    public bool PublicationEligible => FindingEligibility.CanApprove(Run, Id, DecisionOrigin.Human);
    public bool CanPublish(FindingDecision? decision) => FindingEligibility.CanPublish(Run, Id, decision);
}

/// <summary>Validates human decisions without any PR-host writes. Actor must come from
/// authentication, e.g. dashboard-session/header-key; never accept an actor from request JSON
/// or pass a raw key, cookie or session identifier as the actor.</summary>
public sealed partial class FindingDecisionService(IFindingStore store, IFindingDecisionStore decisions, TimeProvider clock, InFlightClaims claims)
{
    /// <summary>Captured runs use observation IDs, including rejected candidates. Only legacy
    /// runs with no capture use full accepted-row dedupe keys. An empty capture is authoritative.</summary>
    public static IReadOnlyList<ResolvedDecisionFinding> ResolveFindings(ReviewRun run)
    {
        var rows = run.Findings.Where(f => f.FindingJson is not null &&
            !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal)).ToArray();
        if (run.FindingObservations is null)
            return rows.Select(f => new ResolvedDecisionFinding(f.DedupeKey, null, f, run)).ToArray();
        return run.FindingObservations.Select(o => new ResolvedDecisionFinding(o.Id.ToString("N"), o,
            o.DedupeKey is null ? null : rows.FirstOrDefault(f => string.Equals(f.DedupeKey, o.DedupeKey, StringComparison.Ordinal)), run))
            .ToArray();
    }

    /// <summary>A completed source row is not a completed execution while durable fix output or its marker is pending.</summary>
    internal static async Task<bool> IsCompletedReviewAsync(IFindingStore store, ReviewRun run, CancellationToken ct)
    {
        if (run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft)) || run.CompletedAt is null || !run.Success)
            return false;
        if (await store.GetSourcePublicationAsync(run.Id, ct).ConfigureAwait(false) is { } source)
            return source.Snapshot.Run.Pr == run.Pr && source.Snapshot.Run.HeadSha == run.HeadSha && source.IsComplete
                && store is IRunExecutionStore markers && await markers.IsExecutionFinalizedAsync(run.Id, ct).ConfigureAwait(false);
        if (store is not IFixContinuationStore checkpoints ||
            await checkpoints.GetFixContinuationAsync(run.Id, ct).ConfigureAwait(false) is not { } checkpoint)
            return true;
        return checkpoint.Selection.HeadSha == run.HeadSha && (checkpoint.Selection.Pr is null || checkpoint.Selection.Pr == run.Pr) &&
            checkpoint.IsComplete && store is IRunExecutionStore executions &&
            await executions.IsExecutionFinalizedAsync(run.Id, ct).ConfigureAwait(false);
    }

    public async Task<FindingDecisionResult> DecideAsync(Guid runId, string findingId, string headSha,
        FindingDecisionState state, string? reason, string authenticatedActor, long expectedVersion, CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null) return new(FindingDecisionStatus.RunNotFound);
        var claimId = Guid.NewGuid();
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out _)) return new(FindingDecisionStatus.Conflict);
        try
        {
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null) return new(FindingDecisionStatus.RunNotFound);
            if (run.Pr != pr || !await IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return new(FindingDecisionStatus.RunNotEditable);
            if (!string.Equals(run.HeadSha, headSha, StringComparison.Ordinal))
                return new(FindingDecisionStatus.RevisionMismatch);
            if (!ResolveFindings(run).Any(f => string.Equals(f.Id, findingId, StringComparison.Ordinal)))
                return new(FindingDecisionStatus.FindingNotFound);
            if (expectedVersion < 0 || expectedVersion == long.MaxValue)
                return new(FindingDecisionStatus.InvalidDecision);
            FindingDecision decision;
            try
            {
                decision = FindingDecision.Record(runId, findingId, headSha, state, reason, authenticatedActor,
                    clock.GetUtcNow(), expectedVersion + 1);
            }
            catch (ArgumentException)
            {
                return new(FindingDecisionStatus.InvalidDecision);
            }
            if (!claims.IsHeldBy(pr, claimId)) return new(FindingDecisionStatus.Conflict);
            if (await decisions.TryAppendFindingDecisionAsync(decision, expectedVersion, ct).ConfigureAwait(false))
                return new(FindingDecisionStatus.Saved, decision.Version, decision);
            var current = (await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false))
                .FirstOrDefault(d => string.Equals(d.FindingId, findingId, StringComparison.Ordinal));
            return new(FindingDecisionStatus.Conflict, current?.Version ?? 0, current);
        }
        finally
        {
            claims.Release(pr, claimId);
        }
    }
}

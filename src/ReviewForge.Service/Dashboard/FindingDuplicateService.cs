using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

public sealed record DuplicateCheckRequest(string HeadSha);
public sealed record DuplicateOverrideRequest(string FindingId, string HeadSha);
public sealed record DuplicateActionResult(bool Accepted, string? ErrorCode);

/// <summary>Claim-protected duplicate checks and explicit human overrides; never writes to the PR.</summary>
public sealed class FindingDuplicateService(IFindingStore store, IFindingDuplicateStore duplicates,
    IPullRequestSource source, InFlightClaims claims, PublishPipeline pipeline, TimeProvider clock)
{
    public Task<DuplicateActionResult> CheckAsync(Guid runId, DuplicateCheckRequest request, CancellationToken ct)
        => WithRunAsync(runId, request.HeadSha, async run =>
        {
            var candidates = FindingDecisionService.ResolveFindings(run)
                .Where(f => f.AcceptedFinding?.Published != true && f.AcceptedFinding?.ThreadId is null)
                .Select(f => (f.Id, Finding: FindingPayloadReader.Read(f.Observation?.FindingJson ?? f.AcceptedFinding?.FindingJson)))
                .Where(f => f.Finding is not null)
                .Select(f => new FindingComparisonCandidate(f.Id, f.Finding!)).ToArray();
            using var context = new ReviewContext(run.Pr, clock.GetUtcNow(), run.Id)
            {
                RunKind = RunKind.ReviewDraft,
                Fetch = new() { PullRequest = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false) },
                DuplicateCandidates = candidates,
            };
            if (!string.Equals(context.RequirePullRequest().SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return new(false, "head-changed");
            await pipeline.CheckAsync(context, ct).ConfigureAwait(false);
            return new(true, null);
        }, ct);

    public Task<DuplicateActionResult> OverrideAsync(Guid runId, DuplicateOverrideRequest request, string actor, CancellationToken ct)
    {
        if (actor is not ("dashboard-session" or "header-key")) return Task.FromResult(new DuplicateActionResult(false, "invalid-actor"));
        if (string.IsNullOrWhiteSpace(request.FindingId) || request.FindingId.Length > 2048)
            return Task.FromResult(new DuplicateActionResult(false, "finding-not-found"));
        return WithRunAsync(runId, request.HeadSha, async run =>
        {
            var finding = FindingDecisionService.ResolveFindings(run).FirstOrDefault(f => f.Id == request.FindingId);
            if (finding is null) return new(false, "finding-not-found");
            if (finding.AcceptedFinding?.Published == true || finding.AcceptedFinding?.ThreadId is not null)
                return new(false, "already-published");
            var assessments = await duplicates.GetAssessmentsAsync(runId, ct).ConfigureAwait(false);
            if (!assessments.Any(a => a.FindingId == request.FindingId && a.HeadSha == run.HeadSha && a.Status == FindingDuplicateStatus.Duplicate))
                return new(false, "duplicate-assessment-required");
            await duplicates.SaveOverrideAsync(new(runId, request.FindingId, run.HeadSha, actor, clock.GetUtcNow()), ct).ConfigureAwait(false);
            return new(true, null);
        }, ct);
    }

    private async Task<DuplicateActionResult> WithRunAsync(Guid runId, string headSha,
        Func<ReviewRun, Task<DuplicateActionResult>> action, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(headSha) || headSha.Length > 256) return new(false, "head-changed");
        var claimId = Guid.NewGuid();
        ReviewRun? run;
        try { run = await store.GetRunAsync(runId, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, "comparison-unavailable"); }
        if (run is null) return new(false, "run-not-found");
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out _)) return new(false, "busy");
        using var stop = new CancellationTokenSource();
        var heartbeat = new ClaimHeartbeat(claims, pr, claimId, claims.Ttl / 3).RunUntilCancelled(stop.Token);
        try
        {
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null) return new(false, "run-not-found");
            if (run.Pipeline != nameof(RunKind.ReviewDraft) || !run.Success || run.CompletedAt is null)
                return new(false, "run-not-editable");
            if (run.HeadSha != headSha) return new(false, "head-changed");
            var current = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(current.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase)) return new(false, "head-changed");
            if (!claims.Renew(run.Pr, claimId)) return new(false, "busy");
            return await action(run).ConfigureAwait(false);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, "comparison-unavailable"); }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await heartbeat.ConfigureAwait(false);
            claims.Release(pr, claimId);
        }
    }
}

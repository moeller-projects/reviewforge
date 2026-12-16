using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

public sealed record DraftFindingResult(
    string FindingId,
    string RuleId,
    string Title,
    string Severity,
    string Category,
    string Description,
    string? Snippet,
    string? Suggestion,
    FindingAnchor? Anchor,
    bool AnchorDowngraded,
    bool Published,
    int? ThreadId,
    FindingVerificationStatus? Verification,
    string? VerificationExplanation)
{
    public FindingComparison? Comparison { get; init; }
    public FindingLikelihood Likelihood { get; init; }
    public string? Trigger { get; init; }
}

public sealed record DraftFindingsResult(
    bool Success,
    string? Error,
    string? ReviewedHeadSha,
    IReadOnlyList<DraftFindingResult> Findings);

public sealed record PublishDraftResult(bool Accepted, int PublishedCount, int AlreadyPublishedCount, string? Error)
{
    public IReadOnlyList<PublishFindingOutcome> Findings { get; init; } = [];
}

public sealed record PublishFindingSelection(string FindingId, long ExpectedDecisionVersion);
public sealed record PublishSelectedDraftRequest(string HeadSha, IReadOnlyList<PublishFindingSelection>? Selections);
public sealed record ReconcileDraftRequest(IReadOnlyList<string> FindingIds);
public sealed record CompareDraftRequest(string HeadSha);
public sealed record CompareDraftResult(bool Accepted, string? ErrorCode, int ComparedCount = 0);
public enum PublishFindingStatus { Posted, AlreadyPosted, Failed, Unknown, NotAttempted, SuppressedDuplicate }
public sealed record PublishFindingOutcome(string FindingId, PublishFindingStatus Status, int? ThreadId = null)
{
    public FindingComparison? Comparison { get; init; }
}
public sealed record PublishSelectedDraftResult(bool Accepted, string? ErrorCode, IReadOnlyList<PublishFindingOutcome> Findings)
{
    public int PostedCount => Findings.Count(f => f.Status == PublishFindingStatus.Posted);
    public int AlreadyPostedCount => Findings.Count(f => f.Status == PublishFindingStatus.AlreadyPosted);
    public int FailedCount => Findings.Count(f => f.Status == PublishFindingStatus.Failed);
    public int UnknownCount => Findings.Count(f => f.Status == PublishFindingStatus.Unknown);
    public int NotAttemptedCount => Findings.Count(f => f.Status == PublishFindingStatus.NotAttempted);
}

/// <summary>Durable query and explicit publication operations for review drafts.</summary>
public sealed class DraftReviewService(
    IFindingStore store,
    IPullRequestSource source,
    InFlightClaims claims,
    RunSubmissionService runs,
    IFindingDecisionStore decisions,
    IOptions<ReviewOptions> reviewOptions,
    IChatClientFactory chatFactory)
{
    private readonly DraftFindingPublisher _Publisher = new(store, source, claims, reviewOptions);
    private readonly DraftFindingQuery _Query = new(store, runs);
    private readonly DraftFindingComparison _Comparison = new(store, source, claims, chatFactory);

    public Task<DraftFindingsResult> GetFindingsAsync(Guid runId, CancellationToken ct)
        => _Query.GetFindingsAsync(runId, ct);

    /// <summary>Compare supplied findings with fresh discussion and return updated copies; never persists or publishes.</summary>
    public Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)> CompareAsync(
        PrKey pr, string headSha, IReadOnlyList<RichFinding> findings, CancellationToken ct)
        => _Comparison.CompareAsync(pr, headSha, findings, ct);

    /// <summary>Refresh discussion coverage only; never approves, publishes or changes an unknown publication intent.</summary>
    public Task<CompareDraftResult> CompareAsync(Guid runId, CompareDraftRequest request, CancellationToken ct)
        => _Comparison.RefreshAsync(runId, request, ct);

    public async Task<PublishDraftResult> PublishAsync(
        Guid runId,
        IReadOnlyList<string>? findingIds,
        CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
            return Rejected(await _Query.MissingRunErrorAsync(runId, ct).ConfigureAwait(false));
        if (!string.Equals(run.Pipeline, RunKind.ReviewDraft.ToString(), StringComparison.Ordinal))
            return Rejected("run is not a review draft");
        if (run.CompletedAt is null)
            return Rejected(await _Query.IncompleteRunErrorAsync(runId, ct).ConfigureAwait(false));
        if (!run.Success)
            return Rejected("review draft failed");

        var rows = run.Findings.Where(f => f.FindingJson is not null).ToArray();
        var selectedIds = findingIds?.ToHashSet(StringComparer.Ordinal);
        if (selectedIds is not null && selectedIds.Count != findingIds!.Count)
            return Rejected("findingIds contains duplicates");
        if (selectedIds is not null && selectedIds.Except(rows.Select(r => r.DedupeKey), StringComparer.Ordinal).Any())
            return Rejected("one or more findingIds do not belong to this draft");

        var claimId = Guid.NewGuid();
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out var holder))
            return Rejected($"a run for this pull request is already in flight ({holder})");

        try
        {
            // Re-read publication intents under the claim, not from a pre-claim snapshot.
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null) return Rejected(await _Query.MissingRunErrorAsync(runId, ct).ConfigureAwait(false));
            rows = run.Findings.Where(f => f.FindingJson is not null).ToArray();
            // Legacy publish-all must not bypass human approval of unverified findings.
            var latest = await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false);
            var eligibleKeys = FindingDecisionService.ResolveFindings(run).Where(f => f.PublicationEligible &&
                    (f.Observation?.Verification != FindingVerificationStatus.Unverified ||
                     latest.Any(d => d.FindingId == f.Id && d.State == FindingDecisionState.Approved && d.HeadSha == run.HeadSha)))
                .Select(f => f.AcceptedFinding!.DedupeKey).ToHashSet(StringComparer.Ordinal);
            if (selectedIds is not null && selectedIds.Except(eligibleKeys, StringComparer.Ordinal).Any())
                return Rejected("one or more selected findings are ineligible or require human approval");
            rows = rows.Where(r => eligibleKeys.Contains(r.DedupeKey)).ToArray();

            var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(currentPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return Rejected("pull request head changed; enqueue a new review draft");

            var selected = rows.Where(r => selectedIds is null || selectedIds.Contains(r.DedupeKey))
                .Select(r => (Id: r.DedupeKey, Row: r)).ToArray();
            var result = await _Publisher.PublishRowsAsync(run, selected, claimId, throwOnFailure: true,
                token => _Comparison.CompareAsync(run.Pr, run.HeadSha, DraftFindingComparison.Candidates(run, selected.Select(s => s.Row)), token), ct).ConfigureAwait(false);
            return new(result.Accepted, result.PostedCount, result.AlreadyPostedCount, result.ErrorCode) { Findings = result.Findings };
        }
        finally
        {
            claims.Release(pr, claimId);
        }
    }

    /// <summary>Technician boundary: missing selection is never publish-all. Approval versions are
    /// checked while holding the same PR claim used by decision mutations.</summary>
    public async Task<PublishSelectedDraftResult> PublishSelectedAsync(Guid runId, PublishSelectedDraftRequest request, CancellationToken ct)
    {
        var selections = request.Selections;
        PublishSelectedDraftResult Reject(string code) => new(false, code,
            selections?.Where(s => s is not null).Select(s => new PublishFindingOutcome(s.FindingId, PublishFindingStatus.NotAttempted)).ToArray() ?? []);
        if (selections is null || selections.Count == 0) return Reject("selection-required");
        if (selections.Any(s => s is null || string.IsNullOrWhiteSpace(s.FindingId)) ||
            selections.Select(s => s.FindingId).Distinct(StringComparer.Ordinal).Count() != selections.Count)
            return Reject("invalid-selection");
        ReviewRun? run;
        try
        {
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null)
                return Reject(await runs.GetStatusAsync(runId, ct).ConfigureAwait(false) is null
                    ? "run-not-found" : "run-not-publishable");
        }
        catch (Exception) { return Reject("publication-unavailable"); }
        if (run.Pipeline != nameof(RunKind.ReviewDraft) || run.CompletedAt is null || !run.Success)
            return Reject("run-not-publishable");
        var claimId = Guid.NewGuid();
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out _)) return Reject("busy");
        try
        {
            // Re-read durable state only after acquiring exclusion, not from a stale browser projection.
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null || run.Pipeline != nameof(RunKind.ReviewDraft) || run.CompletedAt is null || !run.Success)
                return Reject("run-not-publishable");
            var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
            if (status is null || status.State != RunState.Completed || status.Kind != RunKind.ReviewDraft)
                return Reject("run-not-publishable");
            if (!string.Equals(run.HeadSha, request.HeadSha, StringComparison.Ordinal)) return Reject("head-changed");
            var findings = FindingDecisionService.ResolveFindings(run);
            var latest = await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false);
            var selected = new List<(string Id, StoredFinding Row)>();
            foreach (var selection in selections)
            {
                var finding = findings.FirstOrDefault(f => string.Equals(f.Id, selection.FindingId, StringComparison.Ordinal));
                if (finding is null) return Reject("invalid-selection");
                if (!finding.PublicationEligible) return Reject("ineligible-finding");
                var decision = latest.FirstOrDefault(d => string.Equals(d.FindingId, finding.Id, StringComparison.Ordinal));
                if (decision is null || decision.State != FindingDecisionState.Approved ||
                    decision.Version != selection.ExpectedDecisionVersion || decision.HeadSha != run.HeadSha)
                    return Reject("approval-conflict");
                selected.Add((finding.Id, finding.AcceptedFinding!));
            }
            if (selected.Select(s => s.Row.DedupeKey).Distinct(StringComparer.Ordinal).Count() != selected.Count)
                return Reject("invalid-selection");
            return await _Publisher.PublishRowsAsync(run, selected, claimId, throwOnFailure: false,
                token => _Comparison.CompareAsync(run.Pr, run.HeadSha, DraftFindingComparison.Candidates(run, selected.Select(s => s.Row)), token), ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // No host write occurs outside the publisher, which tracks ambiguous outcomes itself.
            return Reject("publication-unavailable");
        }
        finally
        {
            claims.Release(pr, claimId);
        }
    }

    /// <summary>Explicit read-and-audit reconciliation only. Never posts, reopens, votes or
    /// requires the PR to remain at its old head; the aim is to recover a previous outcome.</summary>
    public async Task<PublishSelectedDraftResult> ReconcileSelectedAsync(Guid runId, ReconcileDraftRequest request, CancellationToken ct)
    {
        var ids = request.FindingIds;
        PublishSelectedDraftResult Reject(string code) => new(false, code, []);
        if (ids is null || ids.Count is < 1 or > 100 || ids.Any(string.IsNullOrWhiteSpace)
            || ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) return Reject("invalid-selection");
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null) return Reject("run-not-found");
        if (run.Pipeline != nameof(RunKind.ReviewDraft) || run.CompletedAt is null || !run.Success) return Reject("run-not-publishable");
        var selected = FindingDecisionService.ResolveFindings(run).Where(f => ids.Contains(f.Id, StringComparer.Ordinal)).ToArray();
        if (selected.Length != ids.Count || selected.Any(f => f.AcceptedFinding is null)) return Reject("invalid-selection");
        var claimId = Guid.NewGuid();
        if (!claims.TryClaim(run.Pr, claimId, out _)) return Reject("busy");
        try
        {
            return await _Publisher.ReconcileSelectedAsync(run, selected, claimId, ct).ConfigureAwait(false);
        }
        finally { claims.Release(run.Pr, claimId); }
    }

    private static PublishDraftResult Rejected(string error) => new(false, 0, 0, error);
}
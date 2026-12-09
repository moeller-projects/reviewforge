using System.Text.Json;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Pipeline;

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
    public CandidateOrigin Origin { get; init; }
    public string? AnalyzerId { get; init; }
    public FindingValidatedLocation? ValidatedLocation { get; init; }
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

public sealed record PublishSelectedDraftRequest(string HeadSha, IReadOnlyList<PublishFindingSelection>? Selections);
public sealed record ReconcileDraftRequest(IReadOnlyList<string> FindingIds);
public sealed record CompareDraftRequest(string HeadSha);
public sealed record CompareDraftResult(bool Accepted, string? ErrorCode, int ComparedCount = 0);

/// <summary>Durable query and explicit plain publication for completed normal reviews and drafts.</summary>
public sealed class DraftReviewService(
    IFindingStore store,
    IPullRequestSource source,
    InFlightClaims claims,
    RunSubmissionService runs,
    IFindingDecisionStore decisions,
    IOptions<ReviewOptions> reviewOptions,
    IChatClientFactory chatFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FindingPublisher _Publisher = new(store, source, decisions, chatFactory);

    public async Task<DraftFindingsResult> GetFindingsAsync(Guid runId, CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
            return new DraftFindingsResult(false, await MissingRunErrorAsync(runId, ct).ConfigureAwait(false), null, []);
        if (run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft)))
            return new DraftFindingsResult(false, "run is not a review", null, []);
        if (run.CompletedAt is null)
            return new DraftFindingsResult(false, await IncompleteRunErrorAsync(runId, ct).ConfigureAwait(false), run.HeadSha, []);
        if (!run.Success)
            return new DraftFindingsResult(false, "review draft failed", run.HeadSha, []);
        if (!await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
            return new DraftFindingsResult(false, "review output is still pending", run.HeadSha, []);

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
                    Origin = resolved.Observation?.Origin ?? CandidateOrigin.Unknown, AnalyzerId = resolved.Observation?.AnalyzerId,
                    ValidatedLocation = resolved.Observation?.ValidatedLocation,
                    Likelihood = resolved.Observation?.Likelihood ?? FindingLikelihood.Unknown,
                    Trigger = resolved.Observation?.Trigger,
                });
        }

        return new DraftFindingsResult(true, null, run.HeadSha, findings);
    }

    /// <summary>Compare supplied findings with fresh discussion and return updated copies; never persists or publishes.</summary>
    public Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)> CompareAsync(
        PrKey pr, string headSha, IReadOnlyList<RichFinding> findings, CancellationToken ct)
        => _Publisher.CompareAsync(pr, headSha, findings, ct);

    /// <summary>Refresh discussion coverage only; never approves, publishes or changes an unknown publication intent.</summary>
    public async Task<CompareDraftResult> CompareAsync(Guid runId, CompareDraftRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.HeadSha)) return new(false, "invalid-head");
        ReviewRun? run;
        try { run = await store.GetRunAsync(runId, ct).ConfigureAwait(false); }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, "comparison-unavailable"); }
        if (run is null) return new(false, "run-not-found");
        var pr = run.Pr;
        var claimId = Guid.NewGuid();
        if (!claims.TryClaim(pr, claimId, out _)) return new(false, "busy");
        try
        {
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null) return new(false, "run-not-found");
            if (run.Pr != pr || !await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return new(false, "run-not-publishable");
            if (!string.Equals(request.HeadSha, run.HeadSha, StringComparison.Ordinal)) return new(false, "head-changed");
            var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            if (!string.Equals(current.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase)) return new(false, "head-changed");
            var rows = FindingDecisionService.ResolveFindings(run).Where(f => f.PublicationEligible).Select(f => f.AcceptedFinding!).ToArray();
            var compared = await CompareAsync(pr, run.HeadSha, ComparisonCandidates(run, rows), ct).ConfigureAwait(false);
            var assessments = compared.Findings.ToDictionary(f => f.DedupeKey!, f => f.Comparison!, StringComparer.Ordinal);
            if (!claims.IsHeldBy(pr, claimId)) return new(false, "busy");
            current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            if (!string.Equals(current.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase)) return new(false, "head-changed");
            if (!claims.IsHeldBy(pr, claimId)) return new(false, "busy");
            if (assessments.Count > 0)
                await store.SaveFindingComparisonsAsync(run.Id, run.HeadSha, assessments, ct).ConfigureAwait(false);
            return new(true, null, assessments.Count);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return new(false, "comparison-unavailable"); }
        finally
        {
            claims.Release(pr, claimId);
        }
    }

    public async Task<PublishDraftResult> PublishAsync(
        Guid runId,
        IReadOnlyList<string>? findingIds,
        CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null)
            return Rejected(await MissingRunErrorAsync(runId, ct).ConfigureAwait(false));
        if (run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft)))
            return Rejected("run is not a review");
        if (run.CompletedAt is null)
            return Rejected(await IncompleteRunErrorAsync(runId, ct).ConfigureAwait(false));
        if (!run.Success)
            return Rejected("review draft failed");
        if (!await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
            return Rejected("run-not-publishable");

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
            if (run is null) return Rejected(await MissingRunErrorAsync(runId, ct).ConfigureAwait(false));
            if (run.Pr != pr || !await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return Rejected("run-not-publishable");
            rows = run.Findings.Where(f => f.FindingJson is not null).ToArray();
            if (!rows.Any(r => HasAttempt(run, r) || r.PublicationIntent is not null))
            {
                var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (!string.Equals(currentPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                    return Rejected("pull request head changed; enqueue a new review draft");
            }
            // Legacy publish-all must not bypass human approval of unverified findings.
            var latest = await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false);
            var eligibleKeys = FindingDecisionService.ResolveFindings(run).Where(f =>
                    f.AcceptedFinding is { } row && (HasAttempt(run, row) || row.PublicationIntent is not null || row.Published || f.CanPublish(latest.FirstOrDefault(d => d.FindingId == f.Id))))
                .Select(f => f.AcceptedFinding!.DedupeKey).ToHashSet(StringComparer.Ordinal);
            if (selectedIds is not null && selectedIds.Except(eligibleKeys, StringComparer.Ordinal).Any())
                return Rejected("one or more selected findings are ineligible or require human approval");
            rows = rows.Where(r => eligibleKeys.Contains(r.DedupeKey)).ToArray();

            var selected = rows.Where(r => selectedIds is null || selectedIds.Contains(r.DedupeKey))
                .Select(r => (Id: r.DedupeKey, Row: r)).ToArray();
            var resolved = FindingDecisionService.ResolveFindings(run);
            var publicationSelections = selected.Select(s =>
            {
                var id = resolved.Single(f => f.AcceptedFinding?.DedupeKey == s.Row.DedupeKey).Id;
                return new PublishFindingSelection(id, latest.SingleOrDefault(d => d.FindingId == id)?.Version ?? 0);
            }).ToArray();
            var result = await _Publisher.PublishAsync(run.Id, run.HeadSha, publicationSelections,
                () => claims.IsHeldBy(pr, claimId), reviewOptions.Value.IncludeSuggestedFix, ct, throwOnFailure: true).ConfigureAwait(false);
            var legacyIds = publicationSelections.Select((s, i) => (s.FindingId, selected[i].Id))
                .ToDictionary(s => s.FindingId, s => s.Id, StringComparer.Ordinal);
            return new(result.Accepted, result.PostedCount, result.AlreadyPostedCount, result.ErrorCode)
                { Findings = result.Findings.Select(f => f with { FindingId = legacyIds[f.FindingId] }).ToArray() };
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
            if (!await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return Reject("run-not-publishable");
        }
        catch (Exception) { return Reject("publication-unavailable"); }
        var claimId = Guid.NewGuid();
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out _)) return Reject("busy");
        try
        {
            // Re-read durable state only after acquiring exclusion, not from a stale browser projection.
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null || run.Pr != pr || !await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return Reject("run-not-publishable");
            var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
            if (status is null || status.State != RunState.Completed || status.Kind is not (RunKind.Review or RunKind.ReviewDraft))
                return Reject("run-not-publishable");
            if (!string.Equals(run.HeadSha, request.HeadSha, StringComparison.Ordinal)) return Reject("head-changed");
            var findings = FindingDecisionService.ResolveFindings(run);
            var latest = await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false);
            var selected = new List<(string Id, StoredFinding Row)>();
            foreach (var selection in selections)
            {
                var finding = findings.FirstOrDefault(f => string.Equals(f.Id, selection.FindingId, StringComparison.Ordinal));
                if (finding is null) return Reject("invalid-selection");
                if (finding.AcceptedFinding is { } existing && (existing.Published || existing.PublicationIntent is not null || HasAttempt(run, existing)))
                {
                    selected.Add((finding.Id, existing));
                    continue;
                }
                if (!finding.PublicationEligible) return Reject("ineligible-finding");
                var decision = latest.FirstOrDefault(d => string.Equals(d.FindingId, finding.Id, StringComparison.Ordinal));
                if (!finding.CanPublish(decision) || decision is null ||
                    decision.Version != selection.ExpectedDecisionVersion || decision.HeadSha != run.HeadSha)
                    return Reject("approval-conflict");
                selected.Add((finding.Id, finding.AcceptedFinding!));
            }
            if (selected.Select(s => s.Row.DedupeKey).Distinct(StringComparer.Ordinal).Count() != selected.Count)
                return Reject("invalid-selection");
            return await _Publisher.PublishAsync(run.Id, request.HeadSha, selections,
                () => claims.IsHeldBy(pr, claimId), reviewOptions.Value.IncludeSuggestedFix, ct).ConfigureAwait(false);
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
        if (!await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false)) return Reject("run-not-publishable");
        var selected = FindingDecisionService.ResolveFindings(run).Where(f => ids.Contains(f.Id, StringComparer.Ordinal)).ToArray();
        if (selected.Length != ids.Count || selected.Any(f => f.AcceptedFinding is null)) return Reject("invalid-selection");
        var claimId = Guid.NewGuid();
        var pr = run.Pr;
        if (!claims.TryClaim(pr, claimId, out _)) return Reject("busy");
        try
        {
            run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null || run.Pr != pr || !await FindingDecisionService.IsCompletedReviewAsync(store, run, ct).ConfigureAwait(false))
                return Reject("run-not-publishable");
            return await _Publisher.ReconcileAsync(run.Id, ids, () => claims.IsHeldBy(pr, claimId), ct).ConfigureAwait(false);
        }
        finally { claims.Release(pr, claimId); }
    }

    private static IReadOnlyList<RichFinding> ComparisonCandidates(ReviewRun run, IEnumerable<StoredFinding> rows)
        => rows.Where(row => !row.Published && !row.PublicationAttempted &&
                run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) != true)
            .Select(row => JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
                ?? throw new InvalidOperationException("invalid stored finding")).ToArray();

    private static bool HasAttempt(ReviewRun run, StoredFinding row) => row.PublicationAttempted ||
        run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) == true;

    private static PublishDraftResult Rejected(string error) => new(false, 0, 0, error);

    private async Task<string> MissingRunErrorAsync(Guid runId, CancellationToken ct)
    {
        var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
        if (status is null)
            return "unknown run id";
        if (status.Kind is not (RunKind.Review or RunKind.ReviewDraft))
            return "run is not a review";
        return status.State switch
        {
            RunState.Queued or RunState.Running => "review draft is still running",
            RunState.Failed => "review draft failed",
            RunState.Skipped => "review draft was skipped by the gate",
            _ => "review draft findings are not available",
        };
    }

    private async Task<string> IncompleteRunErrorAsync(Guid runId, CancellationToken ct)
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
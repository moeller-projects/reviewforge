using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;

namespace ReviewForge.Service;

/// <summary>Fresh discussion comparison and claimed, head-pinned refresh of draft evidence only.</summary>
internal sealed class DraftFindingComparison(
    IFindingStore store,
    IPullRequestSource source,
    InFlightClaims claims,
    IChatClientFactory chatFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)> CompareAsync(
        PrKey pr, string headSha, IReadOnlyList<RichFinding> findings, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        timeout.Token.ThrowIfCancellationRequested();
        var threads = await source.GetThreadsAsync(pr, timeout.Token).ConfigureAwait(false);
        var updated = await new FindingComparer(chatFactory, ScribanTextTemplateRenderer.Default)
            .CompareAsync(findings, threads, headSha, timeout.Token).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        return (updated, threads);
    }

    internal async Task<CompareDraftResult> RefreshAsync(Guid runId, CompareDraftRequest request, CancellationToken ct)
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
            if (run.Pipeline != nameof(RunKind.ReviewDraft) || run.CompletedAt is null || !run.Success)
                return new(false, "run-not-publishable");
            if (!string.Equals(request.HeadSha, run.HeadSha, StringComparison.Ordinal)) return new(false, "head-changed");
            var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            if (!string.Equals(current.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase)) return new(false, "head-changed");
            var rows = FindingDecisionService.ResolveFindings(run).Where(f => f.PublicationEligible).Select(f => f.AcceptedFinding!).ToArray();
            var compared = await CompareAsync(pr, run.HeadSha, Candidates(run, rows), ct).ConfigureAwait(false);
            var assessments = compared.Findings.ToDictionary(f => f.DedupeKey!, f => f.Comparison!, StringComparer.Ordinal);
            if (!claims.IsHeldBy(pr, claimId, claimId)) return new(false, "busy");
            current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
            if (!string.Equals(current.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase)) return new(false, "head-changed");
            if (!claims.IsHeldBy(pr, claimId, claimId)) return new(false, "busy");
            if (assessments.Count > 0)
                await store.SaveFindingComparisonsAsync(run.Id, run.HeadSha, assessments, ct).ConfigureAwait(false);
            return new(true, null, assessments.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new(false, ex is TimeoutException or OperationCanceledException ? "comparison-timeout" : "comparison-unavailable");
        }
        finally
        {
            claims.Release(pr, claimId);
        }
    }

    internal static IReadOnlyList<RichFinding> Candidates(ReviewRun run, IEnumerable<StoredFinding> rows)
        => rows.Where(row => !row.Published && !row.PublicationAttempted &&
                run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) != true)
            .Select(row => JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
                ?? throw new InvalidOperationException("invalid stored finding")).ToArray();
}

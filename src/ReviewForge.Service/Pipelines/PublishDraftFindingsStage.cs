using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

/// <summary>Explicit draft publication with per-write claim/head guards and durable intent tracking.</summary>
public sealed class PublishDraftFindingsStage(
    IFindingStore store, IFindingDuplicateStore duplicates, IPullRequestSource source, InFlightClaims claims,
    ReviewOptions options, ReviewRun run, IReadOnlyList<(string Id, StoredFinding Row)> selected,
    Guid claimId, bool throwOnFailure) : IReviewStage
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public string Name => "publish-draft-findings";
    public PublishSelectedDraftResult Result { get; private set; } = new(false, "publication-not-started", []);

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
        => Result = await PublishAsync(ctx, ct).ConfigureAwait(false);

    private async Task<PublishSelectedDraftResult> PublishAsync(ReviewContext ctx, CancellationToken ct)
    {
        var outcomes = selected.Select(s => new PublishFindingOutcome(s.Id, PublishFindingStatus.NotAttempted)).ToArray();
        var index = 0;
        var externalStarted = false;
        string? intentKey = null;
        int? observedThreadId = null;

        async Task ClearPrewriteIntentAsync()
        {
            if (intentKey is null || externalStarted) return;
            var key = intentKey;
            intentKey = null;
            await SetPublicationIntentAsync(key, attempted: false).ConfigureAwait(false);
        }

        async Task<PublishSelectedDraftResult> ResultAsync(string? code = null)
        {
            try { await ClearPrewriteIntentAsync().ConfigureAwait(false); }
            catch (Exception) when (!throwOnFailure)
            {
                outcomes[index] = new(selected[index].Id, PublishFindingStatus.Unknown);
                code = "publication-unknown";
            }
            return new(code is null, code, outcomes);
        }

        try
        {
            if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
            var initialPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(initialPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return await ResultAsync("head-changed").ConfigureAwait(false);
            var currentThreads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
            var overrides = await duplicates.GetOverridesAsync(run.Id, ct).ConfigureAwait(false);
            var suppressed = ctx.DuplicateAssessments.Where(a => a.Status == FindingDuplicateStatus.Duplicate && a.HeadSha == run.HeadSha
                && !overrides.Any(o => o.FindingId == a.FindingId && o.HeadSha == run.HeadSha)).ToDictionary(a => a.FindingId, StringComparer.Ordinal);
            var completedKeys = new Dictionary<string, int?>(StringComparer.Ordinal);
            for (; index < selected.Count; index++)
            {
                externalStarted = false;
                intentKey = null;
                observedThreadId = null;
                if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var row = selected[index].Row;
                if (row.Published || completedKeys.ContainsKey(row.DedupeKey))
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.AlreadyPosted,
                        row.ThreadId ?? completedKeys.GetValueOrDefault(row.DedupeKey));
                    continue;
                }
                var existing = currentThreads.FirstOrDefault(t => string.Equals(t.DedupeKey, row.DedupeKey, StringComparison.Ordinal));
                if (existing is not null)
                {
                    await PersistPublicationAsync(row.DedupeKey, existing.Id, newlyPosted: false).ConfigureAwait(false);
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.AlreadyPosted, existing.Id);
                    completedKeys[row.DedupeKey] = existing.Id;
                    continue;
                }
                if (row.PublicationAttempted ||
                    run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) == true)
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.Unknown);
                    continue;
                }
                if (suppressed.TryGetValue(selected[index].Id, out var assessment))
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.SuppressedDuplicate, assessment.ThreadIds.FirstOrDefault());
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (!string.Equals(currentPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var finding = JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
                    ?? throw new InvalidOperationException("invalid stored finding");
                if (!options.IncludeSuggestedFix) finding = finding with { Suggestion = null };
                intentKey = row.DedupeKey;
                await SetPublicationIntentAsync(intentKey, attempted: true).ConfigureAwait(false);
                if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var pinned = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (!string.Equals(pinned.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                if (!claims.Renew(run.Pr, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                // Once the host call starts, an exception is ambiguous and must be reconciled, never retried blindly.
                externalStarted = true;
                var threadId = finding.Anchor is not null && !finding.AnchorDowngraded
                    ? await source.PostFindingThreadAsync(run.Pr, finding, ct).ConfigureAwait(false)
                    : await source.PostGeneralCommentAsync(run.Pr, CommentFormatter.FormatFinding(finding), row.DedupeKey, ct).ConfigureAwait(false);
                observedThreadId = threadId;
                await PersistPublicationAsync(row.DedupeKey, threadId, newlyPosted: true).ConfigureAwait(false);
                outcomes[index] = new(selected[index].Id, PublishFindingStatus.Posted, threadId);
                completedKeys[row.DedupeKey] = threadId;
            }
            return await ResultAsync(outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-unknown" : null).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (throwOnFailure) throw;
            if (index < outcomes.Length)
                outcomes[index] = new(selected[index].Id, externalStarted ? PublishFindingStatus.Unknown : PublishFindingStatus.Failed, observedThreadId);
            return await ResultAsync(externalStarted ? "publication-unknown" : "publication-failed").ConfigureAwait(false);
        }
        finally { await ClearPrewriteIntentAsync().ConfigureAwait(false); }
    }

    private async Task SetPublicationIntentAsync(string key, bool attempted)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.SetFindingPublicationAttemptedAsync(run.Id, key, attempted, audit.Token).ConfigureAwait(false);
    }

    private async Task PersistPublicationAsync(string key, int threadId, bool newlyPosted)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.RecordFindingPublicationAsync(run.Id, key, threadId, newlyPosted, audit.Token).ConfigureAwait(false);
    }
}

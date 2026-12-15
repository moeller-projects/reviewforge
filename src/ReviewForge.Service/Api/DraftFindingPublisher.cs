using System.Text.Json;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Service;

/// <summary>Durable draft publication and read-only host reconciliation under an existing PR claim.</summary>
internal sealed class DraftFindingPublisher(
    IFindingStore store,
    IPullRequestSource source,
    InFlightClaims claims,
    IOptions<ReviewOptions> reviewOptions)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal async Task<PublishSelectedDraftResult> ReconcileSelectedAsync(ReviewRun run,
        IReadOnlyList<ResolvedDecisionFinding> selected, Guid claimId, CancellationToken ct)
    {
        var outcomes = new List<PublishFindingOutcome>();
        try
        {
            var threads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
            var botId = (await source.GetCurrentUserAsync(ct).ConfigureAwait(false)).Id;
            foreach (var finding in selected)
            {
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return new(false, "busy", outcomes);
                var row = finding.AcceptedFinding!;
                if (row.Published)
                    outcomes.Add(new(finding.Id, PublishFindingStatus.AlreadyPosted, row.ThreadId));
                else if (FindPublication(run, row, threads, botId,
                    row.PublicationAttempted || finding.Observation?.PublicationAttempted == true) is { } thread)
                {
                    await PersistPublicationAsync(run.Id, row.DedupeKey, thread.Id, newlyPosted: false).ConfigureAwait(false);
                    outcomes.Add(new(finding.Id, PublishFindingStatus.AlreadyPosted, thread.Id));
                }
                else outcomes.Add(new(finding.Id, PublishFindingStatus.Unknown));
            }
            return new(outcomes.All(o => o.Status == PublishFindingStatus.AlreadyPosted),
                outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-not-observed" : null, outcomes);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, "reconciliation-unavailable", outcomes);
        }
    }

    internal async Task<PublishSelectedDraftResult> PublishRowsAsync(ReviewRun run,
        IReadOnlyList<(string Id, StoredFinding Row)> selected, Guid claimId, bool throwOnFailure,
        Func<CancellationToken, Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)>> compare,
        CancellationToken ct)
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
            intentKey = null; // Never retry audit cleanup implicitly if it fails.
            await SetPublicationIntentAsync(run.Id, key, attempted: false).ConfigureAwait(false);
        }

        async Task<PublishSelectedDraftResult> ResultAsync(string? code = null)
        {
            try { await ClearPrewriteIntentAsync().ConfigureAwait(false); }
            catch (Exception) when (!throwOnFailure)
            {
                // The durable intent is now uncertain, not permission to repost. Keep
                // all earlier confirmations and leave later selections unattempted.
                outcomes[index] = new(selected[index].Id, PublishFindingStatus.Unknown);
                code = "publication-unknown";
            }
            return new(code is null, code, outcomes);
        }

        try
        {
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
            var initialPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(initialPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return await ResultAsync("head-changed").ConfigureAwait(false);
            Dictionary<string, RichFinding> comparedFindings;
            IReadOnlyList<ReviewThread> currentThreads;
            try
            {
                var compared = await compare(ct).ConfigureAwait(false);
                comparedFindings = compared.Findings.ToDictionary(f => f.DedupeKey!, StringComparer.Ordinal);
                currentThreads = compared.Threads;
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                if (comparedFindings.Count > 0)
                    await store.SaveFindingComparisonsAsync(run.Id, run.HeadSha,
                        comparedFindings.ToDictionary(f => f.Key, f => f.Value.Comparison!, StringComparer.Ordinal), ct).ConfigureAwait(false);
            }
            catch (ComparisonPromptTooLargeException) when (!throwOnFailure && !ct.IsCancellationRequested)
            {
                return new(false, "comparison-context-too-large", outcomes);
            }
            catch (Exception ex) when (!throwOnFailure && !ct.IsCancellationRequested)
            {
                return new(false, ex is TimeoutException or OperationCanceledException ? "comparison-timeout" : "comparison-unavailable", outcomes);
            }
            var botId = (await source.GetCurrentUserAsync(ct).ConfigureAwait(false)).Id;
            var completedKeys = new Dictionary<string, int?>(StringComparer.Ordinal);
            for (; index < selected.Count; index++)
            {
                externalStarted = false;
                intentKey = null;
                observedThreadId = null;
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var row = selected[index].Row;
                if (row.Published || completedKeys.ContainsKey(row.DedupeKey))
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.AlreadyPosted,
                        row.ThreadId ?? completedKeys.GetValueOrDefault(row.DedupeKey));
                    continue;
                }
                var previouslyAttempted = row.PublicationAttempted ||
                    run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) == true;
                var existing = FindPublication(run, row, currentThreads, botId, previouslyAttempted);
                if (existing is not null)
                {
                    await PersistPublicationAsync(run.Id, row.DedupeKey, existing.Id, newlyPosted: false).ConfigureAwait(false);
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.AlreadyPosted, existing.Id);
                    completedKeys[row.DedupeKey] = existing.Id;
                    continue;
                }
                // A prior durable intent with no confirmed thread is an unknown outcome,
                // not permission to retry the host write while thread visibility may lag.
                if (previouslyAttempted)
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.Unknown);
                    continue;
                }
                var finding = comparedFindings[row.DedupeKey];
                if (finding.IsDuplicate)
                {
                    outcomes[index] = new(selected[index].Id, PublishFindingStatus.SuppressedDuplicate) { Comparison = finding.Comparison };
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (!string.Equals(currentPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                finding.PublicationMarker = FindingPublication.Marker(run.Id, run.HeadSha, finding);
                var update = FindingPublication.FindUpdateTarget(currentThreads, finding, botId);
                if (!reviewOptions.Value.IncludeSuggestedFix)
                    finding = finding with { Suggestion = null };
                intentKey = row.DedupeKey;
                await SetPublicationIntentAsync(run.Id, intentKey, attempted: true).ConfigureAwait(false);
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                if (update is not null)
                {
                    currentThreads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
                    update = FindingPublication.FindUpdateTarget(currentThreads, finding, botId)
                        ?? throw new InvalidOperationException("Finding update target is no longer an owned open thread.");
                }
                var pinned = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (!string.Equals(pinned.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await ResultAsync("busy").ConfigureAwait(false);
                // From the moment the host call begins, any exception is ambiguous: reconcile on retry.
                externalStarted = true;
                int threadId;
                if (update is not null)
                {
                    await source.ReplyToThreadAsync(run.Pr, update.Id, FindingPublication.FormatUpdate(finding), ct).ConfigureAwait(false);
                    threadId = update.Id;
                }
                else
                    threadId = finding.Anchor is not null && !finding.AnchorDowngraded
                        ? await source.PostFindingThreadAsync(run.Pr, finding, ct).ConfigureAwait(false)
                        : await source.PostGeneralCommentAsync(run.Pr, CommentFormatter.FormatFinding(finding), row.DedupeKey, ct).ConfigureAwait(false);
                observedThreadId = threadId;
                await PersistPublicationAsync(run.Id, row.DedupeKey, threadId, newlyPosted: update is null).ConfigureAwait(false);
                outcomes[index] = new(selected[index].Id, PublishFindingStatus.Posted, threadId);
                completedKeys[row.DedupeKey] = threadId;
            }
            return await ResultAsync(outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-unknown" : null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !externalStarted)
        {
            throw;
        }
        catch (Exception)
        {
            if (throwOnFailure) throw;
            if (index < outcomes.Length)
                outcomes[index] = new(selected[index].Id, externalStarted ? PublishFindingStatus.Unknown : PublishFindingStatus.Failed, observedThreadId);
            return await ResultAsync(externalStarted ? "publication-unknown" : "publication-failed").ConfigureAwait(false);
        }
        finally
        {
            // Also clean up before rethrowing on the legacy publication boundary.
            // Structured results have already finalized cleanup inside ResultAsync.
            await ClearPrewriteIntentAsync().ConfigureAwait(false);
        }
    }

    private static ReviewThread? FindPublication(ReviewRun run, StoredFinding row, IEnumerable<ReviewThread> threads, string botId, bool attempted)
    {
        var finding = JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
            ?? throw new InvalidOperationException("invalid stored finding");
        return FindingPublication.FindPosted(threads, run.Id, run.HeadSha, finding, botId)
            // Pre-comparison publication intents used the key-only host protocol.
            ?? (attempted && finding.Comparison is null ? threads.FirstOrDefault(t => t.DedupeKey == row.DedupeKey) : null);
    }

    private async Task SetPublicationIntentAsync(Guid runId, string key, bool attempted)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.SetFindingPublicationAttemptedAsync(runId, key, attempted, audit.Token).ConfigureAwait(false);
    }

    private async Task PersistPublicationAsync(Guid runId, string key, int threadId, bool newlyPosted)
    {
        // Browser disconnect must not discard a successful external write. Bound audit IO independently.
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.RecordFindingPublicationAsync(runId, key, threadId, newlyPosted, audit.Token).ConfigureAwait(false);
    }
}

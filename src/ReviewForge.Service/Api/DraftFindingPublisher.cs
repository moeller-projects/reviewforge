using System.Text.Json;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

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
        PublicationBatch batch;
        try
        {
            var prepared = await PrepareBatchAsync(run, claimId, throwOnFailure, compare, ct).ConfigureAwait(false);
            if (prepared.ErrorCode is not null) return new(false, prepared.ErrorCode, outcomes);
            batch = prepared.Batch!;
        }
        catch (Exception) when (!throwOnFailure)
        {
            if (outcomes.Length > 0)
                outcomes[0] = new(selected[0].Id, PublishFindingStatus.Failed);
            return new(false, "publication-failed", outcomes);
        }

        for (var index = 0; index < selected.Count; index++)
        {
            var attempt = await PublishFindingAsync(run, selected[index], batch, claimId, throwOnFailure, ct).ConfigureAwait(false);
            outcomes[index] = attempt.Outcome;
            if (attempt.ErrorCode is not null) return new(false, attempt.ErrorCode, outcomes);
        }
        var code = outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-unknown" : null;
        return new(code is null, code, outcomes);
    }

    // Preparation never creates an intent: every comparison must finish and persist before any attempt.
    private async Task<(PublicationBatch? Batch, string? ErrorCode)> PrepareBatchAsync(ReviewRun run,
        Guid claimId, bool throwOnFailure,
        Func<CancellationToken, Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)>> compare,
        CancellationToken ct)
    {
        if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return (null, "busy");
        var initialPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
        if (!string.Equals(initialPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
            return (null, "head-changed");
        Dictionary<string, RichFinding> comparedFindings;
        IReadOnlyList<ReviewThread> threads;
        try
        {
            var compared = await compare(ct).ConfigureAwait(false);
            comparedFindings = compared.Findings.ToDictionary(f => f.DedupeKey!, StringComparer.Ordinal);
            threads = compared.Threads;
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return (null, "busy");
            if (comparedFindings.Count > 0)
                await store.SaveFindingComparisonsAsync(run.Id, run.HeadSha,
                    comparedFindings.ToDictionary(f => f.Key, f => f.Value.Comparison!, StringComparer.Ordinal), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!throwOnFailure && !ct.IsCancellationRequested)
        {
            return (null, ex is TimeoutException or OperationCanceledException ? "comparison-timeout" : "comparison-unavailable");
        }
        var botId = (await source.GetCurrentUserAsync(ct).ConfigureAwait(false)).Id;
        return (new(comparedFindings, threads, botId), null);
    }

    /// <summary>Owns one intent, host-call admission, confirmation, and definitive prewrite cleanup.
    /// No exception after host-call admission authorizes another write.</summary>
    private async Task<(PublishFindingOutcome Outcome, string? ErrorCode)> PublishFindingAsync(ReviewRun run,
        (string Id, StoredFinding Row) selected, PublicationBatch batch, Guid claimId, bool throwOnFailure, CancellationToken ct)
    {
        var (id, row) = selected;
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

        async Task<(PublishFindingOutcome Outcome, string? ErrorCode)> ResultAsync(PublishFindingOutcome outcome, string? code = null)
        {
            try { await ClearPrewriteIntentAsync().ConfigureAwait(false); }
            catch (Exception) when (!throwOnFailure)
            {
                // Cleanup uncertainty requires reconciliation, not permission to repost.
                outcome = new(id, PublishFindingStatus.Unknown);
                code = "publication-unknown";
            }
            return (outcome, code);
        }

        Task<(PublishFindingOutcome Outcome, string? ErrorCode)> StopAsync(string code)
            => ResultAsync(new(id, PublishFindingStatus.NotAttempted), code);

        try
        {
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await StopAsync("busy").ConfigureAwait(false);
            if (row.Published || batch.CompletedKeys.ContainsKey(row.DedupeKey))
                return await ResultAsync(new(id, PublishFindingStatus.AlreadyPosted,
                    row.ThreadId ?? batch.CompletedKeys.GetValueOrDefault(row.DedupeKey))).ConfigureAwait(false);
            var previouslyAttempted = row.PublicationAttempted ||
                run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) == true;
            var existing = FindPublication(run, row, batch.Threads, batch.BotId, previouslyAttempted);
            if (existing is not null)
            {
                await PersistPublicationAsync(run.Id, row.DedupeKey, existing.Id, newlyPosted: false).ConfigureAwait(false);
                batch.CompletedKeys[row.DedupeKey] = existing.Id;
                return await ResultAsync(new(id, PublishFindingStatus.AlreadyPosted, existing.Id)).ConfigureAwait(false);
            }
            // Thread visibility may lag a prior write; absence never authorizes replay.
            if (previouslyAttempted)
                return await ResultAsync(new(id, PublishFindingStatus.Unknown)).ConfigureAwait(false);
            var finding = batch.Findings[row.DedupeKey];
            if (finding.IsDuplicate)
                return await ResultAsync(new(id, PublishFindingStatus.SuppressedDuplicate) { Comparison = finding.Comparison }).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await StopAsync("busy").ConfigureAwait(false);
            var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(currentPr.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return await StopAsync("head-changed").ConfigureAwait(false);
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await StopAsync("busy").ConfigureAwait(false);
            finding.PublicationMarker = FindingPublication.Marker(run.Id, run.HeadSha, finding);
            var update = FindingPublication.FindUpdateTarget(batch.Threads, finding, batch.BotId);
            if (!reviewOptions.Value.IncludeSuggestedFix)
                finding = finding with { Suggestion = null };
            intentKey = row.DedupeKey;
            await SetPublicationIntentAsync(run.Id, intentKey, attempted: true).ConfigureAwait(false);
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await StopAsync("busy").ConfigureAwait(false);
            if (update is not null)
            {
                batch.Threads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
                update = FindingPublication.FindUpdateTarget(batch.Threads, finding, batch.BotId)
                    ?? throw new InvalidOperationException("Finding update target is no longer an owned open thread.");
            }
            var pinned = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
            if (!string.Equals(pinned.SourceCommitSha, run.HeadSha, StringComparison.OrdinalIgnoreCase))
                return await StopAsync("head-changed").ConfigureAwait(false);
            if (!claims.IsHeldBy(run.Pr, claimId, claimId)) return await StopAsync("busy").ConfigureAwait(false);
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
            batch.CompletedKeys[row.DedupeKey] = threadId;
            return await ResultAsync(new(id, PublishFindingStatus.Posted, threadId)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (throwOnFailure) throw;
            return await ResultAsync(new(id, externalStarted ? PublishFindingStatus.Unknown : PublishFindingStatus.Failed, observedThreadId),
                externalStarted ? "publication-unknown" : "publication-failed").ConfigureAwait(false);
        }
        finally
        {
            // Legacy exceptions also finalize prewrite cleanup before escaping the facade.
            await ClearPrewriteIntentAsync().ConfigureAwait(false);
        }
    }

    private sealed class PublicationBatch(
        IReadOnlyDictionary<string, RichFinding> findings, IReadOnlyList<ReviewThread> threads, string botId)
    {
        internal IReadOnlyDictionary<string, RichFinding> Findings { get; } = findings;
        internal IReadOnlyList<ReviewThread> Threads { get; set; } = threads;
        internal string BotId { get; } = botId;
        internal Dictionary<string, int?> CompletedKeys { get; } = new(StringComparer.Ordinal);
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

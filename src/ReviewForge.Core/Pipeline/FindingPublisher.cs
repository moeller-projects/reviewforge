using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline;

/// <summary>Plain finding publication under the caller's original claim/lease guard.
/// Owns frozen operations, not claims, HTTP, summary/votes or fix orchestration.</summary>
public sealed class FindingPublisher(IFindingStore store, IPullRequestSource source,
    IFindingDecisionStore decisions, IChatClientFactory chatFactory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<(IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads)> CompareAsync(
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

    public async Task<PublishSelectedDraftResult> ReconcileAsync(Guid runId, IReadOnlyList<string> ids,
        Func<bool> guard, CancellationToken ct)
    {
        var outcomes = new List<PublishFindingOutcome>();
        try
        {
            var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Publication run is missing.");
            var threads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
            var writer = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            foreach (var id in ids)
            {
                if (!guard()) return new(false, "busy", outcomes);
                var row = Row(run, id) ?? throw new InvalidOperationException("Publication finding is missing.");
                var thread = FindReceipt(run, row, threads, writer.Id);
                if (row.PublicationRetiredReason is not null || await RetireDriftAsync(run, row, guard, ct).ConfigureAwait(false))
                    outcomes.Add(new(id, PublishFindingStatus.NotAttempted));
                else if (row.Published) outcomes.Add(new(id, PublishFindingStatus.AlreadyPosted, row.ThreadId));
                else if (thread is not null)
                {
                    await ReceiptAsync(run.Id, row, thread.Id).ConfigureAwait(false);
                    outcomes.Add(new(id, PublishFindingStatus.AlreadyPosted, thread.Id));
                }
                else outcomes.Add(new(id, PublishFindingStatus.Unknown));
            }
            return new(outcomes.All(o => o.Status == PublishFindingStatus.AlreadyPosted),
                outcomes.Any(o => o.Status == PublishFindingStatus.NotAttempted) ? "publication-retired" :
                outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-not-observed" : null, outcomes);
        }
        catch (PublicationAuditConflictException)
        {
            outcomes.Add(new(ids[outcomes.Count], PublishFindingStatus.Unknown));
            outcomes.AddRange(ids.Skip(outcomes.Count).Select(id => new PublishFindingOutcome(id, PublishFindingStatus.NotAttempted)));
            return new(false, "publication-audit-conflict", outcomes);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(false, "reconciliation-unavailable", outcomes);
        }
    }

    public async Task<PublishSelectedDraftResult> PublishAsync(Guid runId, string headSha,
        IReadOnlyList<PublishFindingSelection> selections, Func<bool> guard, bool includeSuggestedFix,
        CancellationToken ct, bool throwOnFailure = false)
    {
        var outcomes = selections.Select(s => new PublishFindingOutcome(s.FindingId, PublishFindingStatus.NotAttempted)).ToArray();
        var index = 0;
        var externalStarted = false;
        var attemptAuditUncertain = false;
        string? attemptKey = null;
        int? observedThread = null;
        FindingPublicationIntent? activeIntent = null;
        string? driftReason = null;
        async Task ClearPrewriteAsync()
        {
            if (attemptKey is null || externalStarted) return;
            var key = attemptKey;
            attemptKey = null;
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await store.SetFindingPublicationAttemptedAsync(runId, key, false, audit.Token).ConfigureAwait(false);
        }
        async Task<PublishSelectedDraftResult> ResultAsync(string? error = null)
        {
            try { await ClearPrewriteAsync().ConfigureAwait(false); }
            catch (Exception) when (!throwOnFailure)
            {
                outcomes[index] = new(selections[index].FindingId, PublishFindingStatus.Unknown);
                error = "publication-unknown";
                return new(false, error, outcomes);
            }
            if (!externalStarted && activeIntent is not null && driftReason is not null && guard() && !ct.IsCancellationRequested)
            {
                try
                {
                    var current = await store.GetRunAsync(runId, ct).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Publication run is missing.");
                    var row = current.Findings.Single(f => f.DedupeKey == activeIntent.DedupeKey);
                    if (row.PublicationIntent != activeIntent || row.Published || Attempted(current, row))
                        throw new PublicationAuditConflictException();
                    await RetireDriftAsync(current, row, guard, ct, driftReason).ConfigureAwait(false);
                }
                catch (Exception failure) when (!throwOnFailure)
                {
                    outcomes[index] = new(selections[index].FindingId, PublishFindingStatus.Unknown);
                    return new(false, failure is PublicationAuditConflictException ? "publication-audit-conflict" : "publication-retirement-unavailable", outcomes);
                }
            }
            return new(error is null, error, outcomes);
        }
        try
        {
            if (selections.Select(s => s.FindingId).Distinct(StringComparer.Ordinal).Count() != selections.Count)
                return await ResultAsync("invalid-selection").ConfigureAwait(false);
            for (; index < selections.Count; index++)
            {
                externalStarted = false; attemptAuditUncertain = false; attemptKey = null; observedThread = null; activeIntent = null; driftReason = null;
                var selection = selections[index];
                if (!guard()) return await ResultAsync("busy").ConfigureAwait(false);
                var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
                if (run is null || run.HeadSha != headSha || run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft)))
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                var row = Row(run, selection.FindingId);
                if (row is null) return await ResultAsync("invalid-selection").ConfigureAwait(false);
                activeIntent = row.PublicationIntent;
                if (row.PublicationRetiredReason is not null || await RetireDriftAsync(run, row, guard, ct).ConfigureAwait(false))
                    return await ResultAsync("publication-retired").ConfigureAwait(false);
                if (row.Published)
                {
                    outcomes[index] = new(selection.FindingId, PublishFindingStatus.AlreadyPosted, row.ThreadId);
                    continue;
                }
                var writer = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
                var threads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
                // Recovery precedes current authority/head checks. Later rejection never erases an attempted effect.
                if (Attempted(run, row))
                {
                    var receipt = FindReceipt(run, row, threads, writer.Id);
                    if (receipt is null) outcomes[index] = new(selection.FindingId, PublishFindingStatus.Unknown);
                    else
                    {
                        if (!guard()) return await ResultAsync("busy").ConfigureAwait(false);
                        await ReceiptAsync(runId, row, receipt.Id).ConfigureAwait(false);
                        outcomes[index] = new(selection.FindingId, PublishFindingStatus.AlreadyPosted, receipt.Id);
                    }
                    continue;
                }
                if (await AuthorityErrorAsync(runId, headSha, selection, ct).ConfigureAwait(false) is { } authorityError)
                    return await ResultAsync(authorityError).ConfigureAwait(false);
                var currentPr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (currentPr.Id != run.Pr.PrId || string.IsNullOrWhiteSpace(currentPr.SourceCommitSha))
                    throw new InvalidOperationException("Publication PR identity or head is unavailable.");
                if (!string.Equals(currentPr.SourceCommitSha, headSha, StringComparison.OrdinalIgnoreCase))
                {
                    driftReason = "head-changed";
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                }
                var finding = FindingEligibility.ReadPayload(row.FindingJson)!;
                var intent = row.PublicationIntent;
                if (intent is null)
                {
                    (IReadOnlyList<RichFinding> Findings, IReadOnlyList<ReviewThread> Threads) compared;
                    try
                    {
                        compared = await CompareAsync(run.Pr, headSha, [finding], ct).ConfigureAwait(false);
                        if (!guard()) return await ResultAsync("busy").ConfigureAwait(false);
                        var metadata = compared.Findings.Single().Comparison!;
                        threads = compared.Threads.ToArray();
                        await store.SaveFindingComparisonsAsync(runId, headSha,
                            new Dictionary<string, FindingComparison> { [row.DedupeKey] = metadata }, ct).ConfigureAwait(false);
                        // The comparer contributes metadata only, never replacement accepted payload/location/fix data.
                        if (metadata.Status == FindingComparisonStatus.Duplicate)
                        {
                            var current = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
                            if (metadata.ThreadIds.All(id => current.Any(t => t.Id == id &&
                                    t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending &&
                                    threads.Any(old => old.Id == id && old.Status == t.Status && old.DedupeKey == t.DedupeKey &&
                                        old.Anchor == t.Anchor && old.Comments.SequenceEqual(t.Comments)))))
                            {
                                outcomes[index] = new(selection.FindingId, PublishFindingStatus.SuppressedDuplicate) { Comparison = metadata };
                                continue;
                            }
                            throw new InvalidOperationException("Duplicate discussion changed.");
                        }
                    }
                    catch (Exception) when (!throwOnFailure && !ct.IsCancellationRequested)
                    {
                        return await ResultAsync("comparison-unavailable").ConfigureAwait(false);
                    }
                    finding.PublicationMarker = FindingPublication.Marker(runId, headSha, finding);
                    var update = FindingPublication.FindUpdateTarget(threads, finding, writer.Id);
                    var display = includeSuggestedFix ? finding : finding with { Suggestion = null };
                    var target = new FixSourceTargetIntent(
                        finding.Anchor is { } a && !finding.AnchorDowngraded ? new(a.FilePath, a.StartLine, a.EndLine) : null,
                        CommentFormatter.FormatFinding(display), update?.Id, update?.Anchor,
                        update?.Comments.First(c => c.Origin != ThreadCommentOrigin.System).Text,
                        FindingPublication.FormatUpdate(display));
                    intent = new(1, headSha, writer.Id, selection.FindingId, row.DedupeKey, target,
                        FixSourceComment.From(update?.Comments.First(c => c.Origin != ThreadCommentOrigin.System)), update?.Status, includeSuggestedFix);
                    await ValidateTargetAsync(run.Pr, intent, guard, ct).ConfigureAwait(false);
                    intent = await store.CreateFindingPublicationIntentAsync(runId, intent, ct).ConfigureAwait(false);
                }
                activeIntent = intent;
                intent.Validate();
                if (intent.HeadSha != headSha || intent.FindingId != selection.FindingId || intent.DedupeKey != row.DedupeKey ||
                    !intent.Target.NewBody.Contains(FindingPublication.Marker(runId, headSha, finding), StringComparison.Ordinal))
                    throw new InvalidOperationException("Frozen finding payload changed.");
                await ValidateTargetAsync(run.Pr, intent, guard, ct).ConfigureAwait(false);
                if (await AuthorityErrorAsync(runId, headSha, selection, ct).ConfigureAwait(false) is { } changed)
                    return await ResultAsync(changed).ConfigureAwait(false);
                if (!guard()) return await ResultAsync("busy").ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                attemptAuditUncertain = true;
                using (var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                    await store.AttemptFindingPublicationAsync(runId, intent, audit.Token).ConfigureAwait(false);
                attemptAuditUncertain = false;
                // A failed/unknown audit await is not proof that the durable attempt was never stored.
                attemptKey = row.DedupeKey;
                if (await AuthorityErrorAsync(runId, headSha, selection, ct).ConfigureAwait(false) is { } finalAuthority)
                    return await ResultAsync(finalAuthority).ConfigureAwait(false);
                await ValidateTargetAsync(run.Pr, intent, guard, ct).ConfigureAwait(false);
                // Final HEAD follows every awaited target/store read; original claim+lease immediately precedes write.
                var pinned = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
                if (pinned.Id != run.Pr.PrId || string.IsNullOrWhiteSpace(pinned.SourceCommitSha))
                    throw new InvalidOperationException("Publication PR identity or head is unavailable.");
                if (!string.Equals(pinned.SourceCommitSha, headSha, StringComparison.OrdinalIgnoreCase))
                {
                    driftReason = "head-changed";
                    return await ResultAsync("head-changed").ConfigureAwait(false);
                }
                if (!guard()) return await ResultAsync("busy").ConfigureAwait(false);
                externalStarted = true;
                int threadId;
                if (intent.Target.ExistingThreadId is { } targetId)
                {
                    await source.ReplyToThreadAsync(run.Pr, targetId, intent.Target.UpdateBody, ct).ConfigureAwait(false);
                    threadId = targetId;
                }
                else if (intent.Target.NewAnchor is { } anchor)
                    threadId = await source.PostFindingThreadAsync(run.Pr, finding with
                    {
                        Anchor = new(anchor.FilePath, anchor.StartLine, anchor.EndLine),
                        RenderedPublicationBody = intent.Target.NewBody,
                        Suggestion = intent.IncludeSuggestedFix ? finding.Suggestion : null,
                    }, ct).ConfigureAwait(false);
                else threadId = await source.PostGeneralCommentAsync(run.Pr, intent.Target.NewBody, row.DedupeKey, ct).ConfigureAwait(false);
                observedThread = threadId;
                await ReceiptAsync(runId, row with { PublicationIntent = intent }, threadId).ConfigureAwait(false);
                outcomes[index] = new(selection.FindingId, PublishFindingStatus.Posted, threadId);
            }
            return await ResultAsync(outcomes.Any(o => o.Status == PublishFindingStatus.Unknown) ? "publication-unknown" : null).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (error is PublicationDriftException drift) driftReason = drift.Reason;
            if (throwOnFailure)
            {
                await ResultAsync("publication-failed").ConfigureAwait(false);
                throw;
            }
            var auditConflict = error is PublicationAuditConflictException;
            if (index < outcomes.Length)
                outcomes[index] = new(selections[index].FindingId, externalStarted || attemptAuditUncertain || auditConflict ? PublishFindingStatus.Unknown : PublishFindingStatus.Failed, observedThread);
            return await ResultAsync(auditConflict ? "publication-audit-conflict" : externalStarted || attemptAuditUncertain ? "publication-unknown" : "publication-failed").ConfigureAwait(false);
        }
        finally { await ClearPrewriteAsync().ConfigureAwait(false); }
    }

    private async Task<bool> RetireDriftAsync(ReviewRun run, StoredFinding row, Func<bool> guard, CancellationToken ct, string? provenReason = null)
    {
        if (row.PublicationIntent is not { } intent || row.Published || Attempted(run, row)) return false;
        if (!guard()) throw new InvalidOperationException("Publication guard lost.");
        var writer = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(writer.Id)) throw new InvalidOperationException("Publication writer is unavailable.");
        var threads = await source.GetThreadsAsync(run.Pr, ct).ConfigureAwait(false);
        if (intent.FindReceipt(threads, intent.WriterId) is not null) throw new PublicationAuditConflictException();
        var pr = await source.GetPullRequestAsync(run.Pr, ct).ConfigureAwait(false);
        if (pr.Id != run.Pr.PrId || string.IsNullOrWhiteSpace(pr.SourceCommitSha))
            throw new InvalidOperationException("Publication PR identity or head is unavailable.");
        var reason = provenReason ?? (!string.Equals(pr.SourceCommitSha, intent.HeadSha, StringComparison.OrdinalIgnoreCase) ? "head-changed"
            : writer.Id != intent.WriterId ? "writer-changed"
            : intent.Target.ExistingThreadId is not null && !threads.Any(t => intent.MatchesTarget(t) && t.Status == intent.ExistingStatus)
                ? "target-changed" : null);
        if (reason is null) return false;
        ct.ThrowIfCancellationRequested();
        if (!guard()) throw new InvalidOperationException("Publication guard lost.");
        await store.RetireFindingPublicationAsync(run.Id, intent, reason, ct).ConfigureAwait(false);
        return true;
    }

    private async Task<string?> AuthorityErrorAsync(Guid runId, string head, PublishFindingSelection selection, CancellationToken ct)
    {
        var run = await store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null || run.HeadSha != head || !run.Success) return "head-changed";
        var latest = await decisions.GetFindingDecisionsAsync(runId, ct).ConfigureAwait(false);
        var decision = latest.SingleOrDefault(d => d.FindingId == selection.FindingId);
        return decision?.Version == selection.ExpectedDecisionVersion && FindingEligibility.CanPublish(run, selection.FindingId, decision)
            ? null : "approval-conflict";
    }

    private async Task ValidateTargetAsync(PrKey pr, FindingPublicationIntent intent, Func<bool> guard, CancellationToken ct)
    {
        if (!guard()) throw new InvalidOperationException("Publication guard lost.");
        var writer = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(writer.Id)) throw new InvalidOperationException("Publication writer is unavailable.");
        if (writer.Id != intent.WriterId) throw new PublicationDriftException("writer-changed");
        if (intent.Target.ExistingThreadId is not null)
        {
            var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
            if (!threads.Any(t => intent.MatchesTarget(t) && t.Status == intent.ExistingStatus))
                throw new PublicationDriftException("target-changed");
        }
    }

    private sealed class PublicationAuditConflictException : InvalidOperationException { }

    private sealed class PublicationDriftException(string reason) : InvalidOperationException("Original publication identity changed.")
    {
        public string Reason { get; } = reason;
    }

    private static StoredFinding? Row(ReviewRun run, string id)
    {
        var key = run.FindingObservations is null ? id : run.FindingObservations.SingleOrDefault(o => o.Id.ToString("N") == id)?.DedupeKey;
        return run.Findings.SingleOrDefault(f => f.DedupeKey == key && f.FindingJson is not null);
    }
    private static bool Attempted(ReviewRun run, StoredFinding row) => row.PublicationAttempted ||
        run.FindingObservations?.Any(o => o.DedupeKey == row.DedupeKey && o.PublicationAttempted) == true;

    private static ReviewThread? FindReceipt(ReviewRun run, StoredFinding row, IEnumerable<ReviewThread> threads, string writer)
    {
        if (!Attempted(run, row)) return null;
        if (row.PublicationIntent is { } intent) return intent.FindReceipt(threads, writer);
        // Historical no-intent records only. Never used to fulfill or authorize a new-format operation.
        var finding = JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)
            ?? throw new InvalidOperationException("Invalid historical finding.");
        return FindingPublication.FindPosted(threads, run.Id, run.HeadSha, finding, writer)
            ?? (finding.Comparison is null ? threads.FirstOrDefault(t => t.DedupeKey == row.DedupeKey) : null);
    }
    private async Task ReceiptAsync(Guid runId, StoredFinding row, int threadId)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.RecordFindingPublicationAsync(runId, row.DedupeKey, threadId,
            row.PublicationIntent is { Target.ExistingThreadId: null }, audit.Token).ConfigureAwait(false);
    }
}

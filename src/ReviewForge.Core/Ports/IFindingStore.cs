using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;

/// <summary>FP-keyed finding store: run history and posted findings per PR.</summary>
public interface IFindingStore
{
    /// <summary>Batch current-head latest attempt/success, latest PR-level ordinary review, latest incomplete shell,
    /// and explicitly selected detail IDs. All observed tracker IDs are excluded BEFORE ranking, including
    /// terminal corrections, but only detail IDs are enriched with finding counts. Callers bound detail IDs
    /// to selected per-PR attempts/success/blocker. Select in the database; never load finding payloads.</summary>
    Task<IReadOnlyList<RunSummary>> GetRunSummariesAsync(IReadOnlyCollection<CurrentHeadQuery> heads,
        IReadOnlyCollection<Guid> observedRunIds, IReadOnlyCollection<Guid> detailRunIds, CancellationToken ct);

    Task<PriorRun?> GetLastCompletedRunAsync(PrKey pr, CancellationToken ct);

    /// <summary>Whether a successful completed draft exists for this exact PR head, independent of ordinary-review coverage.</summary>
    Task<bool> HasCompletedDraftAsync(PrKey pr, string headSha, CancellationToken ct);

    Task<IReadOnlyList<string>> GetKnownDedupeKeysAsync(PrKey pr, CancellationToken ct);

    /// <summary>
    /// Saves a run. Upsert semantics: unknown run id → insert (in-flight shell when
    /// CompletedAt/Success say so); known run id → finalize (update head/completion/success,
    /// merge any missing finding rows, keep backfilled thread ids). Non-null
    /// FindingObservations replaces the run-scoped snapshot independently of finding identities;
    /// null preserves an existing snapshot (legacy/reaper caller) and means unavailable on insert.
    /// Rejected observations must never be inserted as dedupe finding rows.
    /// </summary>
    Task SaveRunAsync(ReviewRun run, CancellationToken ct);

    /// <summary>Updates ONLY the diagnostics of an existing run. Missing rows are a no-op:
    /// journaling must never create gate-skipped runs or overwrite publication/observation snapshots.
    /// SaveRunAsync with null diagnostics preserves any existing snapshot.</summary>
    Task UpdateRunDiagnosticsAsync(Guid runId, RunDiagnostics diagnostics, CancellationToken ct);

    /// <summary>Backfill the posted thread id for a finding of the run.</summary>
    Task SetThreadIdAsync(Guid runId, string dedupeKey, int threadId, CancellationToken ct);

    Task MarkFindingPublishedAsync(Guid runId, string dedupeKey, int? threadId, CancellationToken ct);

    /// <summary>Atomically sets the finding's durable host-write intent and, when available,
    /// its observation flag. Does not reconstruct missing observation history. Set before the
    /// host call; clear only when the caller knows no external write started. Missing finding
    /// or run throws. Run finalization must preserve this store-owned flag.</summary>
    Task SetFindingPublicationAttemptedAsync(Guid runId, string dedupeKey, bool attempted, CancellationToken ct);

    /// <summary>Atomically updates only comparison metadata in existing finding payloads and available
    /// observation snapshots. Requires a matching run/head and stored keys; preserves publication audit.</summary>
    Task SaveFindingComparisonsAsync(Guid runId, string headSha,
        IReadOnlyDictionary<string, FindingComparison> comparisons, CancellationToken ct);

    /// <summary>Atomically record a confirmed external thread and its new-post attribution.
    /// Reconciliation (newlyPosted=false) never erases prior attribution. Legacy runs without
    /// observation snapshots remain unavailable rather than having a history reconstructed.</summary>
    Task RecordFindingPublicationAsync(Guid runId, string dedupeKey, int threadId, bool newlyPosted, CancellationToken ct);

    /// <summary>Newest runs for the PR regardless of outcome (failure backoff, diagnostics).</summary>
    Task<IReadOnlyList<ReviewRun>> GetRecentRunsAsync(PrKey pr, int count, CancellationToken ct);

    /// <summary>The run row by id regardless of outcome, or null when unknown. Backs status
    /// read-through after a tracker miss (host restart, retention expiry).</summary>
    Task<ReviewRun?> GetRunAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// In-flight shells (CompletedAt == null) older than <paramref name="olderThan"/>, across
    /// all PRs — startup reaper input. Findings are not loaded.
    /// </summary>
    Task<IReadOnlyList<ReviewRun>> GetStaleShellsAsync(DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>
    /// Deletes runs older than <paramref name="olderThan"/>, keeping at least
    /// <paramref name="minRunsPerPr"/> runs per PR regardless of age and never the latest
    /// completed run per PR (dedupe continuity). Runs with an unconfirmed resolve push are
    /// retained until explicit disposition. Finding rows of pruned runs are deleted
    /// with them. Returns the number of runs pruned.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset olderThan, int minRunsPerPr, CancellationToken ct);

    /// <summary>Connectivity probe for health checks; must not depend on any PR-scoped data.</summary>
    Task<ReviewRun?> GetLastCompletedResolveRunAsync(PrKey pr, CancellationToken ct);

    Task<IReadOnlyList<ResolveAction>> GetResolveActionsAsync(
        PrKey pr, IReadOnlyCollection<int> threadIds, CancellationToken ct);

    Task SaveResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct);

    Task MarkResolveActionRepliedAsync(int id, CancellationToken ct);

    Task<ResolvePushIntent?> GetResolvePushIntentAsync(PrKey pr, Guid runId, CancellationToken ct);
    /// <summary>Insert an immutable pre-push Resolve intent. A run can have only one intent.</summary>
    Task SaveResolvePushIntentAsync(PrKey pr, ResolvePushIntent intent, CancellationToken ct);
    /// <summary>Atomically record push confirmation and supersede older mutable actions with the captured outcomes.
    /// Projected actions skip mutable replies; the immutable intent owns their publication markers.</summary>
    Task ConfirmResolvePushIntentAsync(PrKey pr, Guid runId, DateTimeOffset confirmedAt, CancellationToken ct);
    /// <summary>Distinct PRs with unknown push outcomes or confirmed intents missing replies/summary, paged by PR key.</summary>
    Task<IReadOnlyList<PrKey>> GetPendingResolvePushIntentPrsAsync(PrKey? after, int limit, CancellationToken ct);
    Task<IReadOnlyList<ResolvePushIntent>> GetUnconfirmedResolvePushIntentsAsync(PrKey pr, CancellationToken ct);
    Task<IReadOnlyList<ResolvePushIntent>> GetUnrepliedResolvePushIntentsAsync(PrKey pr, CancellationToken ct);
    Task MarkResolvePushIntentReplyPostedAsync(PrKey pr, Guid runId, int threadId, CancellationToken ct);
    Task MarkResolvePushIntentSummaryPostedAsync(PrKey pr, Guid runId, CancellationToken ct);
    Task PingAsync(CancellationToken ct);
}
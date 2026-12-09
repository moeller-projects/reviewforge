using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;

/// <summary>Durable record of one fix whose commit is intended for — or was pushed to — the
/// PR source branch (CommitOnHead mode). The commit stage persists the rows as a push INTENT
/// (<see cref="Pushed"/> false) BEFORE the external push, confirms them atomically after a
/// successful push, and abandons them on a known head-pin rejection. Ambiguous failures
/// preserve the intent for remote-ancestry recovery before any fix reply is
/// attempted. Only confirmed rows (<see cref="Pushed"/> true) are eligible for reply
/// reconciliation. <see cref="Id"/> is store-assigned (0 on save); <see cref="RunId"/>,
/// <see cref="Pushed"/>, <see cref="ReplyPosted"/> and <see cref="CreatedAt"/> are likewise
/// store-owned on save.</summary>
public sealed record PushedFix(
    int Id,
    Guid RunId,
    string DedupeKey, // finding key, or "thread-{ThreadId}" for commanded fixes
    string CommitSha,
    string CommitSubject,
    int? ThreadId, // resolved live thread when known (commanded fixes)
    bool Pushed, // false = push intent only; true = push confirmed on the remote
    bool AiDrafted, // AI-authored change — replies must carry the AI-generated label
    bool ReplyPosted,
    DateTimeOffset CreatedAt);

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

    Task<IReadOnlyList<string>> GetKnownDedupeKeysAsync(PrKey pr, CancellationToken ct);

    /// <summary>Returns commanded-fix thread ids already recorded as audit rows for this PR.</summary>
    Task<IReadOnlySet<long>> GetCommandedFixThreadIdsAsync(PrKey pr, CancellationToken ct);

    /// <summary>
    /// Saves a run. Upsert semantics: unknown run id → insert (in-flight shell when
    /// CompletedAt/Success say so); known run id → finalize (update head/completion/success,
    /// merge any missing finding rows, keep backfilled thread ids). Non-null
    /// FindingObservations replaces the run-scoped snapshot independently of finding identities;
    /// null preserves an existing snapshot (legacy/reaper caller) and means unavailable on insert.
    /// Rejected observations must never be inserted as dedupe finding rows. Once a source envelope
    /// exists, its immutable run/payload/observation inputs cannot be replaced by a stale finalizer.
    /// </summary>
    Task SaveRunAsync(ReviewRun run, CancellationToken ct);

    /// <summary>Atomically completes an immutable-identical source row, updating only Success/CompletedAt.
    /// Existing successful completion is idempotent; payload, observations and receipt audit are untouched.</summary>
    Task CompleteRunAsync(Guid runId, PrKey pr, string headSha, DateTimeOffset startedAt,
        DateTimeOffset completedAt, CancellationToken ct);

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

    /// <summary>Atomically create once or read the original immutable operation. Never upgrades a legacy attempt.</summary>
    Task<FindingPublicationIntent> CreateFindingPublicationIntentAsync(Guid runId, FindingPublicationIntent intent, CancellationToken ct);

    /// <summary>Terminally retire only an exact, unpublished, positively unattempted operation.
    /// Caller holds its original guard and has observed head/writer/target drift; never clears an attempt.</summary>
    Task RetireFindingPublicationAsync(Guid runId, FindingPublicationIntent intent, string reason, CancellationToken ct);

    /// <summary>Strict operational read; missing is null, malformed/version/context conflicts throw. No legacy fallback.</summary>
    Task<SourcePublicationEnvelope?> GetSourcePublicationAsync(Guid runId, CancellationToken ct);

    /// <summary>Pending source authority for this exact PR, including zero-work bootstraps.</summary>
    Task<IReadOnlyList<SourcePublicationEnvelope>> GetPendingSourcePublicationsAsync(PrKey pr, CancellationToken ct);

    /// <summary>Atomically persist original DATA and its initial bootstrap; no policy or host-effect crash gap.</summary>
    Task<SourcePublicationEnvelope> SaveSourcePublicationDataAsync(ReviewRun run, SourcePublicationEnvelope envelope, CancellationToken ct);

    /// <summary>Create initial source authority against already-durable DATA (format 2 may precede decisions),
    /// or read the original identical snapshot with its latest progress. Format 1 requires approved bindings at creation.
    /// Never backfills old source checkpoints.</summary>
    Task<SourcePublicationEnvelope> CreateSourcePublicationAsync(SourcePublicationEnvelope envelope, CancellationToken ct);

    /// <summary>Atomic expected-revision advance. Format 2 freezes null Allocations to the exact authorized array once,
    /// separately from output progress, checking current decisions and unstarted leaf operations in the same transaction.
    /// Reread after an ambiguous response; a frozen plan can never be cleared, reordered or replaced.
    /// Does not rebuild the run or duplicate receipts. Completion requires a frozen plan and fulfilled original output.</summary>
    Task<SourcePublicationEnvelope> AdvanceSourcePublicationAsync(Guid runId, long expectedRevision,
        SourcePublicationProgress progress, CancellationToken ct);

    /// <summary>Fence a new-format attempt only when its immutable intent is already stored.</summary>
    Task AttemptFindingPublicationAsync(Guid runId, FindingPublicationIntent intent, CancellationToken ct);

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
    /// completed run per PR (dedupe continuity). Finding rows of pruned runs are deleted
    /// with them. Live durable queue rows protect history through execution-marker and acknowledgement gaps,
    /// including when fix delivery is already complete. Returns the number of runs pruned.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset olderThan, int minRunsPerPr, CancellationToken ct);

    /// <summary>Persists the pushed-fix records of a run as push INTENT (Pushed = false).
    /// Called by the commit stage BEFORE the external push so a crash leaves a durable record;
    /// intent rows are invisible to reply reconciliation until confirmed.</summary>
    Task SavePushedFixesAsync(PrKey pr, Guid runId, IReadOnlyList<PushedFix> fixes, CancellationToken ct);

    /// <summary>All canonical rows for one run, including confirmed and already replied rows.</summary>
    Task<IReadOnlyList<PushedFix>> GetPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct);

    /// <summary>Unconfirmed intents for remote-evidence recovery. Absence from the current
    /// remote branch is not proof of rejection; never retry the push from these records.</summary>
    Task<IReadOnlyList<PushedFix>> GetUnconfirmedPushedFixesAsync(PrKey pr, CancellationToken ct);

    /// <summary>Atomically confirms the run's push-intent rows after a successful push
    /// (Pushed = true), making them eligible for reply reconciliation.</summary>
    Task ConfirmPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct);

    /// <summary>Deletes the run's unconfirmed push-intent rows after a rejected push so a
    /// commit that never reached the remote is never reconciled as pushed.</summary>
    Task AbandonPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct);

    /// <summary>Confirmed (Pushed) fixes of this PR whose "Fixed in {sha}" reply has not been
    /// posted yet (crash orphans of prior runs plus the current run's fresh rows).</summary>
    Task<IReadOnlyList<PushedFix>> GetUnrepliedPushedFixesAsync(PrKey pr, CancellationToken ct);

    /// <summary>Marks one pushed-fix row as replied (exactly-once convergence with the
    /// reply-text dedupe check).</summary>
    Task MarkPushedFixRepliedAsync(int pushedFixId, CancellationToken ct);

    /// <summary>Connectivity probe for health checks; must not depend on any PR-scoped data.</summary>
    Task<ReviewRun?> GetLastCompletedResolveRunAsync(PrKey pr, CancellationToken ct);

    Task<IReadOnlyList<ResolveAction>> GetResolveActionsAsync(
        PrKey pr, IReadOnlyCollection<int> threadIds, CancellationToken ct);

    Task SaveResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct);

    /// <summary>Atomically saves a complete original-run rejection/reply batch and abandons its matching
    /// unconfirmed ordinary-resolve canonical intent. Confirmed, replied or conflicting rows fail closed.</summary>
    Task SaveRejectedResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct);

    Task MarkResolveActionRepliedAsync(int id, CancellationToken ct);

    /// <summary>Durably fences a managed reply before the host write; never cleared for the same action.</summary>
    Task MarkResolveActionReplyAttemptedAsync(int id, CancellationToken ct);
    Task PingAsync(CancellationToken ct);
}
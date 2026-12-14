using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;

/// <summary>Legacy record of one review-side fix commit. New review runs do not create these;
/// discovery only confirms remote evidence for old intents and reconciles missing replies.
/// Never retry a push from this record. Its identifier and flags reflect durable-store state.</summary>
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

    /// <summary>Distinct PRs with unconfirmed push intents or confirmed fixes lacking replies,
    /// ordered by PR key after <paramref name="after"/>. Each page is bounded by <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<PrKey>> GetPendingPushedFixPrsAsync(PrKey? after, int limit, CancellationToken ct);

    /// <summary>Unconfirmed intents for remote-evidence recovery. Absence from the current
    /// remote branch is not proof of rejection; never retry the push from these records.</summary>
    Task<IReadOnlyList<PushedFix>> GetUnconfirmedPushedFixesAsync(PrKey pr, CancellationToken ct);

    /// <summary>Atomically confirms legacy intent rows after remote evidence proves the commit
    /// is reachable, making them eligible for reply reconciliation.</summary>
    Task ConfirmPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct);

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
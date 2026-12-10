# Plan 06 — TTL-free in-process PR claims

| | |
|---|---|
| Branch | `cleanup/ttl-free-claims` (base `cleanup/sqlite-queue`, **requires plan 05**) |
| Commit | `refactor(service): use TTL-free PR claims and fenced queue leases` |
| Risk | high: execution ownership, renewal and acknowledgement must fail closed |
| Size | L; no migration is needed, but mixed-version workers remain unsafe |

## Execution ledger

- Ruling: the suggested `cleanup/06-claims` name is reserved in historical, non-landed gh-stack metadata; use `cleanup/ttl-free-claims` above the local Plan 05 branch and leave historical stacks untouched.
- Ruling: use the existing `QueuedRuns.ClaimedBy` text column for unique per-attempt tokens. `ClaimedAt` already supports lease expiry, so no schema migration is required; legacy worker-ID rows remain reclaimable by expiry.
- Verification boundary: builds and tests are authorized. Do not inspect or edit live Aspire/Azure Monitor dashboards or run a service/provider/deployment check.

## Goal

`InFlightClaims` becomes a plain per-PR owner map: claim, check, release. The only heartbeat left
renews the **durable queue lease** of a running review. If renewal fails, throws, or the last confirmed
lease expires, publication stops. This remains a single-Service-instance design; a shared SQLite file
does not make multiple hosts safe.

## Why

- `InFlightClaims` lives in one process. A restart already wipes every claim, so a TTL only covers
  "a release that never happens". Every acquirer already releases in a `finally`.
- Previously, the 2-hour TTL made each short dashboard action start a `ClaimHeartbeat` timer
  (`claims.Ttl / 3` ≈ 40 min) that normally never fired before the action ended. That covered decision saves, batch decisions,
  compare, publish, reconcile and pushed-fix recovery.
- The worker's heartbeat interval is derived from the in-memory TTL and then capped at 3 minutes to fit the
  *durable* lease (10 min). Two timeouts are coupled through one timer.
- After plan 05 the durable queue lease is the only cross-process (crash-restart) mechanism, and it is
  what actually needs renewing.

## Invariants that must still hold

1. At most one owner per PR at any time inside the process (atomic reservation).
2. Only the matching current owner can release its claim (atomic ownership check/removal).
3. A review publishes only while it holds the PR claim **and** its durable queue lease.
4. Every successful `TryClaim` is matched by a `Release` in a `finally`, or by hand-off to the worker
   (enqueue-time claims, which the worker releases).
5. After a restart, a re-claimed queue row acquires a fresh PR claim before executing.
6. A stale execution attempt cannot renew or acknowledge a successor's queue claim, even when both
   attempts have the same logical `RunId` or use the same singleton queue instance.
7. A false renewal, renewal exception or elapsed lease deadline makes the publish guard permanently
   invalid for that attempt. Failure is visible; no background-task fault waits unnoticed until publication ends.
8. The same run is not executed concurrently inside the process. PR-claim hand-off and release must
   distinguish attempts; matching `RunId` alone is not proof of current ownership.

## Steps

### 1. Simplify `InFlightClaims` without weakening attempt ownership

- [x] Remove its clock, TTL, expiry scans and `Renew`. Keep claim/check/release, owner-only removal,
      snapshot/count and acquisition/rejection telemetry. Prefer the existing dictionary/lock unless
      a measured need justifies replacing it.
- [x] Keep logical run IDs available to status, conflict responses and dashboard snapshots. Give an
      executing attempt distinct ownership, or prevent overlapping same-run attempts through an
      equally explicit active-attempt guard. A stale `finally` must not release a successor's PR claim.
- [x] Make enqueue-reservation → worker ownership hand-off atomic. A restarted worker must reserve the
      PR before executing; another run's reservation cannot be stolen. Audit every caller after any
      signature change rather than promising all existing callers compile unchanged.
- [x] Keep short-lived dashboard/recovery claim IDs independent and released in `finally`.

### 2. Fence the durable queue before replacing the heartbeat

The current queue has one `_ClaimWorker` per queue instance, renews by worker/run ID, and acknowledges
with `DELETE ... WHERE RunId = ...`. An expired row can be claimed by another consumer of that same
instance. A `Lost` Boolean alone cannot fence those attempts.

- [x] Carry a unique per-dequeue lease token/claim handle through `IReviewQueue`; keep `RunId` as the
      stable request identity, not the lease identity. Return the committed lease deadline too.
- [x] In `SqliteReviewQueue`, atomically assign the attempt token on claim. Renew and acknowledge only
      the matching current token; renewal must not resurrect an expired lease. Stale acknowledgement
      must leave the successor row untouched. Treat a failed ownership check as lost, not success.
- [x] Update queue-port documentation, worker/preflight calls, shared queue doubles, direct queue
      callers and Infrastructure/Service tests together. Persist a token column via a forward migration
      if needed; never rewrite an applied baseline. Rows predating the token must remain reclaimable
      after their existing lease expires.
- [x] Do not admit concurrent executions of the same run in this process while retiring its older
      attempt. Coordinate queue fencing with the PR-claim hand-off in step 1.

### 3. Lease-only heartbeat and worker lifecycle

- [x] Replace `ClaimHeartbeat` with `QueueLeaseHeartbeat` using the claimed attempt handle, not just
      `RunId`. Keep a sticky lost/faulted state and the last confirmed lease deadline. The publish
      guard checks PR ownership, that state AND the deadline; lack of a timer tick is not proof of life.
- [x] Renewal returning false invalidates the guard immediately. Renewal throwing invalidates it
      before surfacing the exception, cancels work where possible, and fails the run visibly. Do not
      swallow the error or discover it only in the worker's final await.
- [x] Start renewal when the row is dequeued, covering finalized-execution preflight as well as model
      work, publication, finalization and ownership-checked acknowledgement. Stop/await the heartbeat
      on every exit. Preserve failed-preflight records and leave their request reclaimable.
- [x] Derive cadence from the committed lease duration, comfortably below expiry (the current 10-minute
      lease uses a 3-minute cadence). Do not add a new tuning key.
- [x] Keep owner/lease checks immediately before irreversible writes, including replies, votes and
      resolve pushes. An already-started remote call may finish; persist its outcome independently and
      reconcile ambiguity rather than pretending lease fencing can undo that write.
- [x] Preserve independent `RunExecutions` completion markers. A finalized reclaimed request is
      acknowledged only by its current attempt, without re-executing the pipeline.

### 4. Short-lived callers: delete heartbeat scaffolding, `Renew` → `IsHeldBy`

| File | Heartbeat to delete | `Renew` → `IsHeldBy` |
|---|---|---|
| `Api/DraftReviewService.cs` | ≈ 126–127, 184–185, 245–246, plus the matching `CancelAsync`/`await heartbeat` in each `finally` | ≈ 140, 143 |
| `Api/DraftFindingPublisher.cs` | none | ≈ 28, 83, 94, 110, 142, 146, 153, 163 |
| `Dashboard/FindingDecisionService.cs` | ≈ 46–47 + finally | ≈ 70 |
| `Dashboard/FindingDecisionService.Batch.cs` | ≈ 32–33, 41 + finally | ≈ 51: `!claims.IsHeldBy(...) \|\| !claims.Renew(...)` → `!claims.IsHeldBy(...)` |
| `Discovery/PushedFixRecoveryService.cs` | ≈ 38 + finally | none |

Pattern:

```diff
--- a/src/ReviewForge.Service/Api/DraftReviewService.cs
+++ b/src/ReviewForge.Service/Api/DraftReviewService.cs
         if (!claims.TryClaim(pr, claimId, out _)) return new(false, "busy");
-        using var heartbeatStop = new CancellationTokenSource();
-        var heartbeat = new ClaimHeartbeat(claims, pr, claimId, claims.Ttl / 3).RunUntilCancelled(heartbeatStop.Token);
         try
         {
@@
-            if (!claims.Renew(pr, claimId)) return new(false, "busy");
+            if (!claims.IsHeldBy(pr, claimId)) return new(false, "busy");
@@
         finally
         {
-            await heartbeatStop.CancelAsync().ConfigureAwait(false);
-            await heartbeat.ConfigureAwait(false);
             claims.Release(pr, claimId);
         }
```

Keep the `IsHeldBy` checks before each ADO write. They no longer detect expiry, but they still guard against a
bug releasing someone else's claim, they cost nothing, and they keep the code shape identical for review.

### 5. Telemetry

```diff
--- a/src/ReviewForge.Core/Telemetry/ClaimsTelemetry.cs
+++ b/src/ReviewForge.Core/Telemetry/ClaimsTelemetry.cs
-    public static readonly Counter<long> ClaimRenewed =
-        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.claims.renewed_total");
-
-    public static readonly Counter<long> ClaimRenewalFailed =
-        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.claims.renewal_failed_total"); // Renew returned false
-
-    public static readonly Counter<long> ClaimExpired =
-        ReviewForgeTelemetry.Meter.CreateCounter<long>("reviewforge.claims.expired_total"); // expired entry observed
-
```

- [ ] Remove these metrics from any dashboard or alert you run (Aspire or Azure Monitor).
- [x] `AGENTS.md` structure tree (≈ line 33): `ClaimHeartbeat` → `QueueLeaseHeartbeat`.

### 6. Tests

- [x] Update all `InFlightClaims` constructors and ownership-sensitive callers with targeted edits.
      `ReviewWorkerTests` drops its in-memory `Ttl` field. Do not regex-replace nested constructor
      expressions or confuse the removed PR TTL with the retained durable lease deadline.

- [x] `InFlightClaimsTests.cs`:
  - keep: `Second_claim_is_rejected_with_holder_run_id`, `Release_allows_reclaim`,
    `Release_by_other_run_does_not_clear_claim`, `Simultaneous_claims_admit_exactly_one_winner`,
    `ActiveCount_reflects_live_claims`
  - rewrite: `Held_claim_is_only_valid_for_owner_and_ttl` → `Held_claim_is_only_valid_for_owner`
  - delete: `Expired_claim_can_be_replaced`, `Renew_pushes_expiry_forward`, `Renew_returns_false_when_claim_lost`,
    `ClaimHeartbeat_keeps_the_claim_alive_across_its_ttl`
- [x] `ClaimHeartbeatTests.cs` → `QueueLeaseHeartbeatTests.cs` (use `FakeTimeProvider`):
  - renews the current token once per interval and advances its confirmed deadline
  - false renewal or a throwing renewal immediately invalidates the guard and is observed by the worker
  - expiry invalidates the guard even if the heartbeat has not ticked; late renewal cannot resurrect it
  - returns promptly on cancellation and leaves no running timer after preflight or execution exits
- [x] `SqliteReviewQueueTests`: prove stale renew/ack cannot affect a successor, including two consumers
      on the same queue instance; pre-token rows are reclaimable; only the current attempt may acknowledge.
- [x] `ReviewWorkerTests`: block the run before publication, cause renewal false/exception/expiry, and
      prove no later finding, summary, vote, reply or push starts. Assert visible failure and preserved
      durable intent for writes already started.
- [x] Test atomic enqueue-to-worker hand-off, non-overlapping same-run attempts and a stale `finally`
      that cannot release a successor's PR reservation.
- [x] `BatchFindingDecisionTests.Heartbeat_renews_one_batch_claim_while_append_is_blocked` →
      `Batch_claim_is_held_while_append_is_blocked`: block the append, assert `ActiveCount == 1` and that a
      competing `TryClaim` fails, release, assert `ActiveCount == 0`. Drop the `renewed_total` meter listener.

## Verification

```bash
git grep -n "ClaimHeartbeat\|claims.Renew\|ClaimExpired\|ClaimRenewed\|ClaimRenewalFailed\|renewed_total" -- src tests
# Only explicit retirement assertions may remain; durable lease expiry itself is required.
git grep -n "TryClaim(" -- src    # Review every current caller for release or atomic worker hand-off.
git grep -n "Acknowledge\|RenewClaim" -- src tests  # Audit matching attempt-token ownership everywhere.
```

Claim audit checklist (record in this ledger; include it in a PR description if one is later authorized):

| Call site | Released by |
|---|---|
| `RunSubmissionService` ≈ 48 | its own catch / not-accepted path, otherwise the worker's `finally` |
| `DiscoveryService` ≈ 309 | its own not-accepted path, otherwise the worker's `finally` |
| `ReviewWorker` ≈ 92 | `finally` ≈ 208 |
| `DraftReviewService` ≈ 125, 181, 244, 303 | each method's `finally` |
| `FindingDecisionService` ≈ 45, `.Batch` ≈ 39 | `finally` |
| `PushedFixRecoveryService` ≈ 36 | `finally` (guarded by `claimed`) |

## Acceptance criteria

- [x] All eight invariants above are covered by tests plus the claim/release audit; single-instance
      deployment remains explicit.
- [x] No background timer is started for dashboard actions (verified by source audit; runtime profiling was not needed).
- [x] Lease false/exception/expiry blocks subsequent external writes. Stale acknowledgement and PR
      release cannot affect a successor; migration and finalized-reclaim regressions still pass.

## Risks & rollback

- A run that hangs (for example, a stuck model call without a timeout) now keeps its PR claim until cancellation
  or restart. Before, the heartbeat renewed it for as long as the process lived, so nothing changes in practice.
- A missed `Release` would now wedge a PR until restart instead of for 2 hours. The audit table is the mitigation.
- No schema migration was needed, but stop old writers before replacing the binary. Mixed old/new
  workers are unsafe because the old worker has no attempt-token publication guard. Keep one Service
  instance per database; a code rollback is only safe after old writers are stopped and the queue is quiescent.

## PR description

> Simplifies `InFlightClaims` to an owner map without TTL, and removes `ClaimHeartbeat` timers from all dashboard
> and recovery actions. The worker uses fenced per-attempt durable leases; false renewal, exceptions
> and expiry block publication, and stale attempts cannot acknowledge or release a successor's work.
> Reuses the existing queue schema and includes the port change and claim/release audit. Removes only the retired in-process
> renewal/expiry metrics, not durable lease recovery.

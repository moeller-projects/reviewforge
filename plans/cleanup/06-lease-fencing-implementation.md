# Draft implementation plan — fenced execution attempts

Status: implemented locally and independently reviewed. Windows verification, task evidence and
accepted limitations are recorded in [the execution ledger](06-lease-fencing-progress.md). Ubuntu
CI and live operational checks remain unperformed. No commit, push, merge, production migration
or deployment is authorized by this document.

This is the execution breakdown for [Plan 06](06-ttl-free-claims.md), not a competing design.
It addresses the stale acknowledgement and fail-open durable-renewal risks reviewed on
`cleanup/sqlite-queue`.

## Baseline and existing work

- Reviewed and verified base: `cleanup/sqlite-queue`, `cbf0d74c`.
- Existing candidate: local `cleanup/ttl-free-claims`, `584f439c`, directly based on that queue work.
  It already introduces `QueueLease`, `ClaimedReviewRequest`, per-dequeue tokens in `ClaimedBy`,
  attempt-aware PR claims, and `QueueLeaseHeartbeat`. Inspect/reuse this candidate before writing
  replacement code. Its presence is not proof that its behavior or coverage meets this plan.
- This session ran locked restore, the full Release solution build with `-warnaserror`, and all
  Core, Infrastructure, Service and Architecture test projects on Windows/.NET SDK 11.0.101.
  All passed. Line coverage: Core 95.95%, Infrastructure 95.86%, Service 97.70%; Architecture is
  intentionally exempt. No coverage thresholds were changed.
- These results apply to `cbf0d74c`, not the candidate, Linux, live deployments, or the new race cases.

### Baseline verification commands

```bash
dotnet restore ReviewForge.slnx --locked-mode
dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror
failed=0
for name in Core Infrastructure Service Architecture; do
  dotnet test "tests/ReviewForge.$name.Tests/ReviewForge.$name.Tests.csproj" \
    --no-build --no-restore --configuration Release \
    -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura || failed=1
done
exit "$failed"
```

Run projects separately and retain each exit code; do not let a later passing project mask an
earlier failure. Coverage reports are generated under the corresponding test-project directories.

## Scope and safety contract

Keep one Service process with its configured worker concurrency. A shared SQLite file does not
provide distributed PR ownership. Do not claim active-active or rolling-overlap deployment safety.

Deliver these invariants together:

1. `RunId` is the logical request identity; every dequeue/reclaim has a fresh attempt token.
2. Only the matching live token can renew or acknowledge the durable row. Expiry is inclusive:
   at the deadline, renewal/ack fail and reclaim is permitted.
3. A publication guard is true only while the exact PR attempt owns its reservation and its last
   confirmed queue lease is valid. False renewal, exception or observed expiry is sticky loss.
4. Queue ownership changes cannot admit two executing attempts of the same run in this process.
   Cancellation is cooperative; retain the old PR owner until its work has actually stopped.
5. Enqueue reservation to execution ownership transfers atomically. Cleanup removes only the
   exact owner it acquired; stale cleanup cannot release a successor.
6. Renewal covers preflight through completion and acknowledgement. Failure is observed promptly,
   cancels work, and cannot remain hidden until the pipeline has published.
7. No new external write starts after a final ownership/expiry check rejects the attempt.
   There is no atomic transaction between SQLite ownership and an Azure DevOps request: an
   already-started remote operation can finish. Persist/reconcile its result rather than retrying it.
8. Failed preflight preserves durable execution records and leaves the request reclaimable.
   Finalized executions are acknowledged without rerunning; skipped runs remain unpersisted.

Non-goals: new queue backends, a distributed PR-lock service, force-push/rebase support, new tuning
keys, transcripts, or unrelated queue/dashboard refactoring. Keep ports/adapters and existing
claim/head-pin/fast-forward publication protections.

## Chosen implementation shape

### Queue port and database

Reuse the candidate's small domain records in `Core/Ports/IReviewQueue.cs`:

- `QueueLease(RunId, Token, ExpiresAt)`.
- `ClaimedReviewRequest(Request, Lease)` returned by `ReadAllAsync`.
- `RenewClaim(QueueLease)` returns the newly committed lease or an explicit ownership-loss result.
- `Acknowledge(QueueLease)` reports whether that exact live attempt deleted the row.

Keep logical request/status projections free of lease ownership tokens. No public REST/MCP shape
change is needed. Replace every run-ID-only renewal/ack caller; do not retain an unsafe overload.

Prefer storing a fresh token in the existing nullable TEXT `QueuedRuns.ClaimedBy` column, as the
candidate does. Continue storing the renewal timestamp in `ClaimedAt`; compute the returned deadline
from the timestamp actually used by the transaction and the existing ten-minute lease duration.
No schema migration is necessary if the column constraints and every reader permit this use.

In immediate transactions, take the operation's clock sample after obtaining the write transaction.
Match run ID, token and live database lease for renew/ack; inspect affected-row count and return
success only after commit. Reclaim at the complementary expiry boundary. Failed or ambiguous
commits must not be reported as confirmed ownership. A heartbeat must also enforce its last locally
confirmed deadline; successful database IO does not automatically erase locally observed loss.

Legacy machine/process strings in `ClaimedBy` need no parsing: leave them claimed until expiry,
then replace them with a fresh token on reclaim. Do not edit the initial migration. If inspection
proves a schema change necessary, stop and design a forward migration before proceeding.

### In-process ownership

Use the existing lock/dictionary seam in `Queue/InFlightClaims.cs`, with logical run ID and owner
token stored separately. Enqueue reservations and short-lived actions may use their unique claim ID
as reservation token; workers use the dequeue attempt token after an atomic transfer/acquire.

Remove the in-process TTL/renewal machinery in accordance with Plan 06. Preserve logical run IDs
in conflict responses and dashboard snapshots. Use attempt-specific checks for execution guards and
owner-specific removal for cleanup. A same-run conflicting attempt is not permission to steal the
reservation or to acknowledge the only recoverable queue request.

### Lease lifetime

Keep one small `QueueLeaseHeartbeat` responsible for the current confirmed lease, sticky failure,
and execution cancellation. Derive its cadence from the lease; retain the existing three-minute cap
for ten-minute production leases. Use `TimeProvider` and explicit synchronization, not timing sleeps.

The guard checks the deadline itself even when no heartbeat tick has run. Race delayed renewal
against expiry/loss checks: a delayed success must never overwrite sticky loss or authorize a write
across an unconfirmed lease gap. Validate token/run identity on renewal responses.

Start immediately on dequeue. Use the linked attempt cancellation token for preflight and pipeline
work, not only the host-stopping token. Failure persistence and recording an already-started external
outcome need an independent bounded cleanup token, not the cancelled execution token.

Stop/await the heartbeat on every exit. Serialize final acknowledgement against heartbeat updates,
using the latest confirmed live handle. No exception in ack, heartbeat shutdown, context disposal or
failure persistence may bypass owner-only PR cleanup. Do not create a durable completion marker
unless the corresponding terminal run exists; do not overwrite a successor's state from stale work.

## Tasks

Estimates are relative sizes, not delivery-date promises. Each implementation slice includes its
regressions. Keep externally visible behavior safe at every commit; do not wire a new port into the
worker while leaving unsafe renewal/ack paths active. Some contract changes must land together.

### T01 — Reconcile and verify the existing candidate

- Estimate: S; reliability: high. Dependencies: none.
- Review `cbf0d74c..584f439c` against all eight invariants, not just API names.
- Inventory changed callers and tests; distinguish implemented, proven, and missing requirements.
- Record the chosen target branch/base before execution. Preserve the current review checkout;
  use the existing isolated candidate checkout or an explicitly arranged isolated workspace.
- On the approved target, run the candidate build and suites before additional changes, retaining
  failures as baseline evidence. Do not inherit the queue branch's green results.

Done when: a requirement-to-code/test checklist identifies exactly which candidate changes can be
kept and which remaining tasks require corrections. Do not reimplement a safeguard already proven.

### T02 — Prove durable fencing end to end

- Estimate: M; reliability: high. Hard dependency: T01.
- Scope: `Core/Ports/IReviewQueue.cs`, `Infrastructure/Persistence/SqliteReviewQueue.cs`,
  `Testing/InMemoryReviewQueue.cs`, every dequeue/renew/ack caller and queue tests.
- Add behavioral regressions before missing implementation. Where practical, demonstrate the old
  run-ID-only ack/renew defect on the base before migrating test calls to the new contract.
- Prove A expires, B reclaims with a different token, A's renew/ack cannot change B's row, and B can
  renew/ack. Run with both the same singleton queue and separate queue instances.
- Test just-before, exactly-at and just-after deadline boundaries; absent rows; wrong run/token;
  a lease that expired without any successor; and a committed renewal extending the deadline.
- Seed a populated database with legacy `ClaimedBy` strings and confirm expiry-based reclaim.
- Retain FIFO, capacity, trigger/kind/force/head/trace round trips and read-only status behavior.
- Keep test-double semantics deliberate: shared ordinary tests need a usable fake, while durable
  ownership/expiry claims must be established against real SQLite, not only that fake.

Done when: no production run-ID-only renew/ack remains, schema compatibility is recorded, and
real-SQLite tests prove stale attempts cannot modify a current claim.

### T03 — Prove attempt-owned PR reservation and cleanup

- Estimate: M; reliability: low for lifecycle races. Hard dependency: T02.
- Scope: `Queue/InFlightClaims.cs`, `Reviews/ReviewWorker.cs`, submission/discovery rollback,
  `InFlightClaimsTests`, `ReviewWorkerTests`, `ExecutionReclaimTests`.
- Test atomic enqueue-reservation transfer, restart acquisition without a reservation, and rejection
  when another logical run owns the PR.
- Deliver two attempts for the same run through the same queue instance. Hold A behind a test gate;
  B must not build/execute a second pipeline, steal the PR owner, or delete its recovery request.
- Release A, then allow recovery/finalized preflight. Assert no overlapping execution and no
  accidental terminal-state overwrite.
- Exercise stale release and enqueue rollback after transfer; neither can remove an attempt owner.
- Inject ack/disposal failures and prove context cleanup and exact-owner PR release still occur.
- Audit every `TryClaim`/transfer path for rollback or a matching `finally`; keep snapshots/counts
  and conflict holder IDs meaningful after removing TTL.

Done when: deterministic gated tests prove single-process non-overlap and stale-finally safety,
including same-run attempts rather than only different-run conflicts.

### T04 — Make lease loss sticky through the entire worker lifetime

- Estimate: M; reliability: low. Hard dependency: T03.
- Scope: `Queue/QueueLeaseHeartbeat.cs`, `Reviews/ReviewWorker.cs`, heartbeat/worker/reclaim tests.
- Use fake time and gates to cover renewal success, ownership rejection, IO exception, wrong token,
  expired return value, expiry without any tick, and a delayed renewal racing an observed deadline.
- Assert invalidity is permanent, cancellation is requested promptly, and a delayed success cannot
  restore the guard. Observe failure while the pipeline is still blocked, not only at final await.
- Block each lifecycle boundary: finalized-marker read, run-shell read, pipeline, finalization,
  failure persistence, and acknowledgement. Verify the lease remains covered or the attempt stops.
- Preserve terminal durable records on preflight failure; do not acknowledge uncertain preflight.
- Distinguish host shutdown from lease loss. Assert there is no leaked timer or background fault.
- Ensure a skipped run is never persisted merely because its lease later fails.

Done when: the worker cannot treat a lost lease as success or initiate further guarded work,
preflight cancellation is responsive, and cleanup paths preserve recoverability and ownership.

### T05 — Audit and test the actual external-write boundaries

- Estimate: M; reliability: low. Hard dependency: T04.
- Scope: `Core/Pipeline/PublishGuardChecks.cs` and write call sites in `PublishFindingsStage`,
  `TriageThreadsStage`, `CommitFixesStage`, `ResolveCommitPushStage`, `ReplyCommentsStage`,
  `PushedFixPublisher`, and relevant Service manual-publication paths.
- Reuse the common guard. Check immediately before each external write, after any intervening
  awaited preparation/read/persistence operation; an early loop/stage guard alone is insufficient.
- Specifically inspect `ReplyCommentsStage`: it currently checks once at the start of an action,
  then awaits reply-text persistence/remote reads before reply and optional status-change writes.
  Cover loss during those awaits and between reply and status change. Preserve the rule against
  closing another person's thread; do not broaden configured bot-thread closure.
- Parameterize tests using real stages and shared fake ports for findings, updates, summaries,
  votes, replies, status changes, and both push paths. Cause loss at the final pre-write gate and
  assert no subsequent port write starts, even if a test operation ignores cancellation.
- Also start a write while ownership is valid, lose the lease in flight, then release its result.
  Verify confirmed outcomes/unknown intent are retained using bounded independent persistence;
  later recovery reconciles without blind retry. For resolve's mutable-action stop, protect the
  unconfirmed run from retention and require operator-reviewed disposition; automatic immutable
  remote-evidence reconciliation remains Plan 08r work. Never undo evidence of a write that happened.
- Keep head-pin, creator/command authorization, comment-watermark and fast-forward/CAS tests intact.

Done when: a written call-site audit plus real-stage regressions establish each side-effect boundary;
synthetic stages called `vote` or `push` alone are not sufficient evidence.

### T06 — Finish short-lived callers, documentation and integrated verification

- Estimate: M; reliability: high for cleanup, low for operational validation.
  Hard dependencies: T03, T04, T05.
- Remove obsolete heartbeat/renew scaffolding from `DraftReviewService`, `DraftFindingPublisher`,
  `FindingDecisionService` and its batch partial, and `PushedFixRecoveryService`. Keep final
  owner checks and exact-owner release. Do not add queue leases to these unqueued operations.
- Keep acquisition/rejection/count telemetry and durable queue recovery telemetry; remove only
  retired in-process expiry/renewal instruments and migrate their tests/documentation.
- Update README, AGENTS, dashboard recovery guidance, and Plan 06's acceptance evidence. Record the
  remaining single-instance restriction and a caller-by-caller claim/release/write audit.
- Run locked restore, Release build and all four test projects with existing coverage gates;
  obtain both Windows and Ubuntu CI results. Run dashboard JS regression tests when its available
  runtime is confirmed; no new dependency/framework is needed.
- Verify fresh and populated database startup, repeated initialization, claimed-before-shell status,
  expired reclaim, finalized-without-diagnostics recovery, startup failure, and stale-owner races.

Done when: every invariant has concrete test/audit evidence, all gates pass without exclusions or
threshold reductions, and the change is described without claiming distributed-host safety.

## Dependencies and delivery

Hard path: T01 → T02 → T03 → T04 → T05 → T06. Short-lived caller inventory and documentation can
be prepared alongside T04/T05; shipping their TTL removal before attempt ownership is sound is not
an independent safe release. T02/T03 contract changes may require one atomic integration commit.

Prefer completing/reviewing `cleanup/ttl-free-claims` to inventing another competing branch. Do not
merge, cherry-pick, push, or replace its work without a subsequent implementation/integration request.

## Open decisions and blockers

- U01 — Implementer + reviewer: validate the existing candidate against this checklist, especially
  preflight cancellation, delayed renewal, final ack ordering and actual external-write guards.
- U02 — Operator: inventory deployed binaries and pending/claimed rows before deployment. Even
  without DDL, old binaries can still perform run-ID-only deletes and must not overlap new writers.
- U03 — Operator: arrange a disposable trusted-HTTPS/test-PR environment if live recovery/write
  validation is desired. Local automated authorization is not production or live-ADO authorization.
- U04 — Implementer: document the expiry-clock assumption and bound database waits. Local deadline
  checks must fail closed even when renewal is blocked; do not present wall-clock leases as a
  guarantee against arbitrary system-clock changes or already-started remote writes.

## Deployment, rollback and residual risk

1. Before deployment, separately authorize stopping submissions and gracefully draining/stopping
   all old workers and manual publication/recovery actions. Verify no old writer remains.
2. Preserve a consistent backup and an inventory of pending/claimed requests. Do not clear the
   queue or manually rewrite claim owners to accelerate rollout.
3. Start one compatible Service instance. Confirm queued/claimed status read-through and eventual
   expiry-based recovery; monitor renewal failures, reclamations, startup and persistence errors.
4. For rollback, stop new writers first, preserve the current database/queue inventory and select
   a compatible binary. Returning to the SQLite-only base reintroduces the known ownership risks;
   returning to a Memory-mode binary also abandons durable work unless explicitly handed off.
   Validate the recovery path before resuming submissions. A code revert alone is not rollback proof.

Remaining limits: cancellation cannot recall an Azure DevOps call already sent, and a local PR map
cannot coordinate multiple Service hosts. Deterministic tests do not establish production disk
contention, machine-crash durability, or live Azure DevOps ambiguity handling. No such deployment or
live-service checks were performed in this planning session.

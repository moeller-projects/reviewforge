# Cleanup implementation ledger

## Scope and authorization

- Source: [00-index.md](00-index.md) and cleanup plans 01–11, including the confirmed decisions and gates.
- Implementation baseline: `5d0274c9` (`main`). Plan 05 is a local child commit; Plan 06 is being implemented above it.
- Restore, build, and tests are authorized. Do not start Aspire/service, call live providers, inspect operational data or dashboards, deploy, push, create PRs, or merge without separate authorization.
- Preserve the existing harness worktree. Node 24.21.0 and Yarn 1.22.22 are available through fnm; no `package.json` or Yarn lockfile exists, so no Yarn install is needed.
- Plan 06 commit and branch push are user-authorized. No PR creation or merge has been performed or authorized.

## Preflight rulings

- Historical cleanup commits and closed PRs are not landed work. Re-check the current branch before using any old diff as evidence.
- Plan 05 starts from `5d0274c9`, where `Persistence:QueueMode` still selected Memory. It was implemented independently on local branch `cleanup/sqlite-queue` and committed as `cbf0d74c`.
- The suggested Plan 06 branch `cleanup/06-claims` is reserved in historical, non-landed gh-stack metadata. Use `cleanup/ttl-free-claims` above `cleanup/sqlite-queue`; leave historical stack records untouched.
- Plan 06 stores a unique dequeue-attempt GUID in the existing `QueuedRuns.ClaimedBy` text field. `ClaimedAt` already supports expiry, so no schema migration is required; old worker-ID claims remain reclaimable by expiry.
- The in-process PR-claim map is intentionally single-Service-instance coordination. A shared SQLite file does not make multiple Service instances safe.
- Live Aspire/Azure Monitor dashboard or alert cleanup is not authorized. Static repository search is not proof about external dashboards.

## Implementation status

| Unit | Status and remaining gate |
|---|---|
| 01 | Documentation slice is committed locally on `cleanup/docs` (`51b4245d`). Aspire configuration/startup validation remains gated. |
| 02 | Warning/audit cleanup and ledger follow-ups are committed locally on `cleanup/config-warnings` through `f5296a69`; this branch is separate from the queue stack. No push/PR/merge. |
| 03 | Migration deployment inventory is operator-gated; do not edit an applied baseline without the required forward-migration path. |
| 04 | Provider/package/wire parity and live provider evidence remain gated. |
| 05 | SQLite-only production queue committed locally as `cbf0d74c`; tests/build with coverage passed. Live worker-crash recovery and the 10-minute lease window were not operationally tested. |
| 06 | Implemented and verified on `cleanup/ttl-free-claims`; its commit and branch push are authorized, with no PR/merge. Live queue timing and external dashboard/alert inventory remain unverified. |
| 07–09 | Not started in this stack. Preserve the dependency order and all allowlist, watermark, publication, and recovery gates. |
| 08b | Blocked on stopped writers and a complete operator-backed legacy drain/disposition. |
| 10b | Blocked on representative successful checkout measurements; do not remove the pool based on elapsed time. |
| 11b | Operational inventory and rollout gates remain; remove only explicitly approved switches. |

## Plan 05 evidence

- Production now registers `SqliteReviewQueue` only; `Persistence:QueueMode` and the production in-memory queue were removed. The in-memory implementation remains a shared test double.
- Added claimed-row status read-through so a queue claim without a run shell is reported as awaiting lease reclamation; stored running/completed shells retain their status.
- Updated source, tests, README, AGENTS.md, dashboard guidance, migration documentation, and Plan 05.
- Recorded verification before the Plan 05 commit: locked restore, Release build, Core/Infrastructure/Service/Architecture tests with coverage, and dashboard Node tests passed; `git diff --check` and QueueMode/production-ReviewQueue searches were clean.
- No live worker-crash recovery, service/provider check, database inventory, deployment, push, PR, or merge was performed.

## Plan 06 implementation notes

- `InFlightClaims` is a non-expiring per-PR map. Logical run IDs remain available for status; queue attempts get distinct owner tokens. Enqueue reservation transfer and release are token-checked.
- Queue delivery carries a unique attempt token and committed deadline. SQLite renewal and acknowledgement match that token and reject expiry; acknowledgement cannot delete a successor's row.
- Queue renewal is the worker's only heartbeat. It starts before finalized-execution preflight; publication guards require both exact PR-attempt ownership and a live confirmed queue lease. Renewal false/exception/expiry fails publication closed. Short dashboard/recovery actions no longer start heartbeat timers.
- Existing independent `RunExecutions` completion markers and queue rows predating token values are preserved. No schema migration was needed; mixed old/new workers remain unsafe, and one Service instance per database is required.
- Claim/release audit: `RunSubmissionService` and `DiscoveryService` release rejected enqueues and otherwise hand off their reservation; `ReviewWorker` transfers to the current queue token, releases only that token, and releases a still-current enqueue reservation on preflight cleanup. Draft, decision, batch-decision, and pushed-fix recovery claims release their own claim IDs in `finally`.
- External telemetry/dashboard inventories were not checked; only repository references can be reported.

## Verification record

- Plan 05 verification is recorded above and was completed before its local commit.
- Plan 06 final verification: Release build succeeded with warnings as errors; Core, Infrastructure and Service test projects passed their 95% coverage gates (line coverage: 96.04%, 95.88% and 97.56% respectively); Architecture tests passed. The Architecture boundary allowlist was updated for the two new queue-port value types.
- `git diff --check` and source audits for retired claim-heartbeat APIs, production queue registrations, and ownership-sensitive claim checks were run after the final edits.
- Never report Aspire startup, provider parity, live queue timing, deployment, external dashboard/alert inventory, or production-drain evidence as verified unless separately authorized and performed. External dashboards/alerts and the 10-minute lease window were not inspected operationally.

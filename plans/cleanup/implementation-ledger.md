# Cleanup implementation ledger

## Scope and authorization

- Source: [00-index.md](00-index.md) and cleanup plans 01–11, including the confirmed decisions and gates.
- Implementation baseline: `5d0274c9` (`main`). Plans 05, 06, and 07 have separate branches and open PRs; Plan 08a is a local integration branch with Plans 06/07 merged locally.
- Restore, build, and tests are authorized. Do not start Aspire/service, call live providers, inspect operational data or dashboards, deploy, push, create a Plan 08a PR, or merge without separate authorization.
- Preserve the existing harness worktree. Node 24.21.0 and Yarn 1.22.22 are available through fnm; no `package.json` or Yarn lockfile exists, so no Yarn install is needed.
- Implemented Plans 01, 02, 05, 06 and 07 have open PRs (#109–#113); no plan branch has been merged. PR #89 is closed, not merged. Plan 08a is committed locally; no push or PR exists.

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
| 01 | Documentation slice is on `cleanup/docs` (`51b4245d`); PR #109 is open, not merged. Aspire configuration/startup validation remains gated. |
| 02 | Warning/audit cleanup and ledger follow-ups are on `cleanup/config-warnings` through `f5296a69`; PR #110 is open, not merged. This branch is separate from the queue stack. |
| 03 | Implementation is unblocked by the accepted fresh-empty-database baseline for every target. `cleanup/03-profiling` exists; implementation remains pending. No reused-database compatibility is claimed. |
| 04 | Provider/package/wire parity and live provider evidence remain gated. |
| 05 | SQLite-only production queue committed as `cbf0d74c`; PR #111 is open, not merged. Tests/build with coverage passed. Live worker-crash recovery and the 10-minute lease window were not operationally tested. |
| 06 | Implemented on `cleanup/ttl-free-claims` (`584f439c`); PR #112 is open, not merged. Live queue timing and external dashboard/alert inventory remain unverified. |
| 07 | Implemented on `cleanup/07-fixers` (`abb7ea0b`); PR #113 is open, not merged. Production allowlist overrides remain unverified before rollout. |
| 08a | Implemented on `cleanup/08a-retire-fixit`; PR #117 is open, not merged. Its diff overlaps Plan 07/PR #113; coordinate before merging. |
| 08r | Implemented on `cleanup/08r-durable-resolve-push-intent`; PR #118 is open, stacked on #117, not merged. |
| 08b | Implemented and verified on `cleanup/08b-remove-commit-on-head` (`c511ab06`); PR #119 is open, stacked on #118, not merged. Fresh-database premise applies to every target. |
| 09 | Not started; follows 08b under the confirmed fresh-database baseline. |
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

## Plan 08a progress

- Started from `origin/main` with Plans 06 and 07 merged locally. Plan 08a is committed on `cleanup/08a-retire-fixit`; PR #117 is open and unmerged.
- `/fixit` is inert across review gates, pending-thread classification, discovery, resolve gates, and comment collection; deferred resolve retries and new-head reviews remain eligible. Regression tests cover bot acknowledgements and the `/fixitnow` boundary.
- Removed the active commanded-fix and review CommitOnHead paths, including commit/push stages and configuration. Deterministic review fixes are suggestion-only; Resolve is the sole edit/commit path, with commit identity under `Resolve`.
- 08a preserved legacy pushed-fix recovery without depending on active PR inventory or review eligibility. 08r added Resolve-owned intent/recovery. 08b removes the legacy system under the accepted fresh-database premise; no legacy-row preservation is required.
- Updated README, AGENTS.md, the bot-account setup script, prompt/profile docs, cleanup index and this ledger. Plan 08a is committed as `3488c78d`; PR #117 is open, not merged.

## Plan 08r progress

- Implemented and committed on `cleanup/08r-durable-resolve-push-intent`, based on `cleanup/08a-retire-fixit` at `3488c78d`. PR #118 is open and stacked on #117; neither PR is merged or deployed.
- Resolve now writes an immutable, bounded, run-scoped push intent before the CAS push. Confirmation is durable; discovery reconciles remote ancestry and captured replies without rerunning the agent, edits, commits, or pushes.
- Unknown or force-pushed-away commits remain pending and visible for operator disposition. Retention protects runs with incomplete intents and prunes completed intents with their runs.
- Recovery runs before new-review inventory and eligibility checks. The dashboard reports Resolve recovery. Added migration, shared fakes, persistence/recovery regressions, and migration/retention tests.
- Production deployment and live host behavior remain unverified. The accepted fresh-database premise unblocks 08b implementation but is a deployment prerequisite.

## Plan 08b progress

- Removed the review-side `PushedFix` recovery, persistence, formatter and command-key exclusions while retaining Resolve push-intent recovery and its records.
- Added `DropPushedFixes`; migration tests verify the retired table is dropped while populated Resolve actions/intents and `RunExecutions` survive. Repeated startup and model-snapshot coherence are covered.
- Updated README, AGENTS.md, dashboard, migration and cleanup-plan docs with the fresh-database-only deployment constraint.
- Release suite with coverage passed: Core 95.45%, Infrastructure 96.39%, Service 97.41%; Architecture tests passed. No provider, operational telemetry, database inventory or deployment checks were run.

## Verification record

- Plan 05 verification is recorded above and was completed before its local commit.
- Plan 06 final verification: Release build succeeded with warnings as errors; Core, Infrastructure and Service test projects passed their 95% coverage gates (line coverage: 96.04%, 95.88% and 97.56% respectively); Architecture tests passed. The Architecture boundary allowlist was updated for the two new queue-port value types.
- Plan 08a final verification: Release solution build passed with warnings as errors; the full Release suite passed with all Core, Infrastructure and Service line-coverage gates above 95% and Architecture tests passing. `git diff --check`, stale-reference searches and the PowerShell parser check passed.
- Plan 08r verification: Release build passed with warnings as errors (0 warnings/errors); the full Release suite passed with Core 95.46%, Infrastructure 96.26%, and Service 97.48% line coverage, plus Architecture tests. No Aspire, live-provider, operational-data, or deployment checks were run.
- `git diff --check` and source audits for retired claim-heartbeat APIs, production queue registrations, and ownership-sensitive claim checks were run after the final edits.
- Never report Aspire startup, provider parity, live queue timing, deployment, external dashboard/alert inventory, or production-drain evidence as verified unless separately authorized and performed. External dashboards/alerts and the 10-minute lease window were not inspected operationally.

# Cleanup implementation ledger

This file preserves the independently recorded queue-stack and documentation/configuration
execution snapshots. Their original local-only statuses and authorizations describe those
sessions, not current merge state or permission for new operations. Plans 01/02 are now present
in `origin/main`; Plans 05/06 are the queue stack. See
[06-lease-fencing-progress.md](06-lease-fencing-progress.md) for subsequent Plan 06 fixes,
verification and accepted limits. The current merge resolves documentation conflicts only;
no fresh merged-tree test result is implied.

## Queue-stack execution snapshot (Plans 05/06)

### Scope and authorization

- Source: [00-index.md](00-index.md) and cleanup plans 01–11, including the confirmed decisions and gates.
- Implementation baseline: `5d0274c9` (`main`). Plans 05, 06, and 07 have separate branches and open PRs; Plan 08a is a local integration branch with Plans 06/07 merged locally.
- Restore, build, and tests are authorized. Do not start Aspire/service, call live providers, inspect operational data or dashboards, deploy, push, create a Plan 08a PR, or merge without separate authorization.
- Preserve the existing harness worktree. Node 24.21.0 and Yarn 1.22.22 are available through fnm; no `package.json` or Yarn lockfile exists, so no Yarn install is needed.
- Implemented Plans 01, 02, 05, 06 and 07 have open PRs (#109–#113); no plan branch has been merged. PR #89 is closed, not merged. Plan 08a is committed locally; no push or PR exists.

### Preflight rulings

- Historical cleanup commits and closed PRs are not landed work. Re-check the current branch before using any old diff as evidence.
- Plan 05 starts from `5d0274c9`, where `Persistence:QueueMode` still selected Memory. It was implemented independently on local branch `cleanup/sqlite-queue` and committed as `cbf0d74c`.
- The suggested Plan 06 branch `cleanup/06-claims` is reserved in historical, non-landed gh-stack metadata. Use `cleanup/ttl-free-claims` above `cleanup/sqlite-queue`; leave historical stack records untouched.
- Plan 06 stores a unique dequeue-attempt GUID in the existing `QueuedRuns.ClaimedBy` text field. `ClaimedAt` already supports expiry, so no schema migration is required; old worker-ID claims remain reclaimable by expiry.
- The in-process PR-claim map is intentionally single-Service-instance coordination. A shared SQLite file does not make multiple Service instances safe.
- Live Aspire/Azure Monitor dashboard or alert cleanup is not authorized. Static repository search is not proof about external dashboards.

### Implementation status

| Unit | Status and remaining gate |
|---|---|
| 01 | Documentation slice is on `cleanup/docs` (`51b4245d`); PR #109 is open, not merged. Aspire configuration/startup validation remains gated. |
| 02 | Warning/audit cleanup and ledger follow-ups are on `cleanup/config-warnings` through `f5296a69`; PR #110 is open, not merged. This branch is separate from the queue stack. |
| 03 | Implementation is unblocked by the accepted fresh-empty-database baseline for every target. `cleanup/03-profiling` exists; implementation remains pending. No reused-database compatibility is claimed. |
| 04 | Implemented on `feat/04-upstream-responses-client` from `84ceb33f`, using upstream 11.1.0 with existing OpenAI 2.15.0. Authorized locked restore, Release build and all local test/coverage suites passed. Live-provider smoke evidence remains gated; see the Plan 04 execution snapshot below. |
| 05 | SQLite-only production queue committed as `cbf0d74c`; PR #111 is open, not merged. Tests/build with coverage passed. Live worker-crash recovery and the 10-minute lease window were not operationally tested. |
| 06 | Implemented on `cleanup/ttl-free-claims` (`584f439c`); PR #112 is open, not merged. Live queue timing and external dashboard/alert inventory remain unverified. |
| 07 | Implemented on `cleanup/07-fixers` (`abb7ea0b`); PR #113 is open, not merged. Production allowlist overrides remain unverified before rollout. |
| 08a | Implemented on `cleanup/08a-retire-fixit`; PR #117 is open, not merged. Its diff overlaps Plan 07/PR #113; coordinate before merging. |
| 08r | Implemented on `cleanup/08r-durable-resolve-push-intent`; PR #118 is open, stacked on #117, not merged. |
| 08b | Implemented and verified on `cleanup/08b-remove-commit-on-head` (`c511ab06`); PR #119 is open, stacked on #118, not merged. Fresh-database premise applies to every target. |
| 09 | Not started; follows 08b under the confirmed fresh-database baseline. |
| 10b | Blocked on representative successful checkout measurements; do not remove the pool based on elapsed time. |
| 11b | Operational inventory and rollout gates remain; remove only explicitly approved switches. |

### Plan 05 evidence

- Production now registers `SqliteReviewQueue` only; `Persistence:QueueMode` and the production in-memory queue were removed. The in-memory implementation remains a shared test double.
- Added claimed-row status read-through so a queue claim without a run shell is reported as awaiting lease reclamation; stored running/completed shells retain their status.
- Updated source, tests, README, AGENTS.md, dashboard guidance, migration documentation, and Plan 05.
- Recorded verification before the Plan 05 commit: locked restore, Release build, Core/Infrastructure/Service/Architecture tests with coverage, and dashboard Node tests passed; `git diff --check` and QueueMode/production-ReviewQueue searches were clean.
- No live worker-crash recovery, service/provider check, database inventory, deployment, push, PR, or merge was performed.

### Plan 06 implementation notes

- `InFlightClaims` is a non-expiring per-PR map. Logical run IDs remain available for status; queue attempts get distinct owner tokens. Enqueue reservation transfer and release are token-checked.
- Queue delivery carries a unique attempt token and committed deadline. SQLite renewal and acknowledgement match that token and reject expiry; acknowledgement cannot delete a successor's row.
- Queue renewal is the worker's only heartbeat. It starts before finalized-execution preflight; publication guards require both exact PR-attempt ownership and a live confirmed queue lease. Renewal false/exception/expiry fails publication closed. Short dashboard/recovery actions no longer start heartbeat timers.
- Existing independent `RunExecutions` completion markers and queue rows predating token values are preserved. No schema migration was needed; mixed old/new workers remain unsafe, and one Service instance per database is required.
- Claim/release audit: `RunSubmissionService` and `DiscoveryService` release rejected enqueues and otherwise hand off their reservation; `ReviewWorker` transfers to the current queue token, releases only that token, and releases a still-current enqueue reservation on preflight cleanup. Draft, decision, batch-decision, and pushed-fix recovery claims release their own claim IDs in `finally`.
- External telemetry/dashboard inventories were not checked; only repository references can be reported.

### Plan 08a integration with main

- Merged `origin/main` at `30485063` into `cleanup/08a-retire-fixit` on user request. No other branch was updated and no push was requested.
- Preserved `/fixit` retirement and suggestion-only reviews while retaining main's final publication guards, bounded independent bookkeeping, resolve unconfirmed-push evidence and retention protection.
- Migrated newly inherited boundary tests away from retired command/review-push paths. Legacy-recovery cases now seed PR-owned confirmed rows through the shared fake; their initial failure and subsequent passing run were observed.
- Merged-tree Windows Release build passed with warnings as errors. Core, Infrastructure and Service coverage suites passed (96.37%, 95.85%, 97.55% line coverage); Architecture tests passed. No coverage gate was weakened.
- Ubuntu CI and live-service behavior were not verified. The merge remains local until a separate push request.

### Plan 08a execution snapshot

The following records the original implementation session, not current PR/merge state.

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

### Verification record

- Plan 05 verification is recorded above and was completed before its local commit.
- Plan 06 final verification: Release build succeeded with warnings as errors; Core, Infrastructure and Service test projects passed their 95% coverage gates (line coverage: 96.04%, 95.88% and 97.56% respectively); Architecture tests passed. The Architecture boundary allowlist was updated for the two new queue-port value types.
- Plan 08a final verification: Release solution build passed with warnings as errors; the full Release suite passed with all Core, Infrastructure and Service line-coverage gates above 95% and Architecture tests passing. `git diff --check`, stale-reference searches and the PowerShell parser check passed.
- Plan 08r verification: Release build passed with warnings as errors (0 warnings/errors); the full Release suite passed with Core 95.46%, Infrastructure 96.26%, and Service 97.48% line coverage, plus Architecture tests. No Aspire, live-provider, operational-data, or deployment checks were run.
- `git diff --check` and source audits for retired claim-heartbeat APIs, production queue registrations, and ownership-sensitive claim checks were run after the final edits.
- Never report Aspire startup, provider parity, live queue timing, deployment, external dashboard/alert inventory, or production-drain evidence as verified unless separately authorized and performed. External dashboards/alerts and the 10-minute lease window were not inspected operationally.

## Plan 04 execution snapshot

- User requested implementation and a new feature branch. Reused the clean, existing linked worktree;
  its git directory differs from the common directory and it is not a submodule. Workspace is
  harness-owned; creation time unknown; base `84ceb33f` (`main` and the starting docs branch).
  `feat/upstream-responses-client` already existed, so created `feat/04-upstream-responses-client`
  instead and removed the automatically inherited local upstream. No existing branch was changed.
- Upstream `Microsoft.Extensions.AI.OpenAI` 11.1.0's cached manifest targets net11.0 and requires
  AI.Abstractions >= 11.1.0 / OpenAI >= 2.15.0, matching existing pins. Inspected its exact published
  source commit `ec513f282588f3913b27da41b51bca01c333b3a7` for raw options, SSE, cached-token
  mapping, local reasoning IDs and local-history behavior. This is static compatibility evidence,
  not proof of the restored binary or either live provider.
- Added factory-level assertions before switching both provider paths to upstream `AsIChatClient()`.
  Removed nine vendor source files, eight dedicated test files and local continuation-token tests.
  Every factory test remains, including the version-dependent background-resume case. Codex SSE,
  governor and finding-comparison test files and production wrappers are unchanged.
- Updated all five affected package locks using cached NuGet manifest/hash metadata. Ruling:
  without restore authorization, record these as unvalidated lock edits rather than claiming a
  generated/locked restore — CI must confirm the complete graph before adoption.
- Initial implementation had no authorization for restore/build/tests, so its baseline and TDD
  red/green cycle were not run. The user subsequently authorized restore, build and all tests;
  the verification below supersedes that initial verification gap. No live provider calls,
  standalone service/Aspire startup, sandbox PR writes, push, commit or deployment was performed.
  No coverage gate was weakened.
- Static evidence: removed-type/license-header `git grep` over `src`/`tests` returned no matches.
  `git -c core.whitespace=cr-at-eol diff --check` passed; existing lockfiles are tracked as CRLF
  without text normalization, so the CR-at-EOL-aware check preserves their established format.
- Final independent static review (round 1): comment, no concrete code defects found against
  `84ceb33f`. Covered both factory paths, vendor deletions, factory assertions, all five lockfiles
  and production callers. Confirmed source-level parity and no dangling references; did not run
  restore/build/tests or providers. Subsequent local verification is recorded below; deployment
  adoption remains gated on separately authorized provider/resolve smoke evidence.

### Plan 04 authorized local verification

- Initial locked restore failed with NU1403 because the manually seeded `.nupkg.sha512` byte hash
  differs from NuGet's lock content hash. `dotnet restore ReviewForge.slnx --force-evaluate` corrected
  only the new package's hash in the five affected locks; dependency versions stayed unchanged.
  Subsequent `dotnet restore ReviewForge.slnx --locked-mode` passed.
- `dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror` passed without
  warnings/errors, including after the test-only assertion correction below.
- Each Core/Infrastructure/Service/Architecture project passed `dotnet test tests/<project>
  --no-build --no-restore --configuration Release -p:CollectCoverage=true
  -p:CoverletOutputFormat=cobertura`. Core line coverage: 95.61%; Infrastructure: 98.77%;
  Service: 97.59%; Architecture exempt. Every retained factory/background, Codex streaming,
  governor and finding-comparison contract case passed.
- First Infrastructure run exposed an overstrict new assertion: replayed function arguments were
  pretty-printed JSON with the same values. The test now parses arguments and asserts function
  identity, argument value and correlated tool result. The subsequent full suite and 95% gate
  passed; no production behavior was changed to satisfy the test.
- With fnm Node 24.21.0, `node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs` passed.
  Python 3.9.13 `python -m unittest discover -s tools/review-quality -p 'test_*.py'` passed.
- Logs are outside the repository in `/tmp/plan04-{restore,restore-refresh,build,core,infrastructure,
  service,architecture,dashboard,python}.log`. These are Windows-local results, not Ubuntu CI or
  live-provider evidence. No external model calls or sandbox writes were authorized or run.

### Plan 04 publication preparation

- Merged `origin/main` into the feature branch by fast-forward from `84ceb33f` to `7bbdf0ae`.
  The incoming changes were documentation-only; the uncommitted implementation diff was preserved
  byte-for-byte, with no conflicts or stash needed.
- Before publication, detected separately introduced OpenTelemetry Hosting/OTLP 1.22.0 and
  Scalar.AspNetCore 3.5.0 upgrades. The user explicitly approved including them as a separate
  dependency commit; the upstream adapter still uses AI 11.1.0 and OpenAI 2.15.0.
- Reverified the combined tree: locked restore and Release solution build with warnings as errors
  passed; Core, Infrastructure and Architecture passed in the full-solution run. That command hit
  the execution timeout before Service completed, so reran the full Service project separately
  with a longer timeout: passed. Coverage remained Core 95.61%, Infrastructure 98.77% and Service
  97.59%; Architecture exempt. Dashboard Node 24 and Python review-quality suites passed too.
- Publication-run logs: `/tmp/plan04-publish-{restore,build,tests,service,dashboard,python}.log`.
  Live-provider/Resolve smoke checks and Ubuntu CI remain unverified. Keep the harness-owned
  worktree for review feedback; no cleanup or deployment is authorized.

## Documentation/configuration execution snapshot (Plans 01/02)

### Scope and authorization

- Source of requirements: [00-index.md](00-index.md) and plans 01–11, including confirmed decisions.
- Implementation base: `5d0274c9` (`main`); user requested requirements preflight, implementation,
  fnm-managed Node/Yarn and `gh stack`.
- Existing harness-managed T3 linked worktree (machine-local absolute path intentionally omitted
  from this repository ledger); creation time unknown; initially `chore/implement-cleanup-plan`;
  clean before edits. Preserve this worktree.
- Restore, dependency installation, build, tests, Aspire/service startup, provider calls,
  sandbox writes, deployment, pushes and PR creation are not authorized by the implementation
  request alone. No historical authorization is inherited from deleted execution notes.
- Confirmed tooling: Git 2.56.1, gh 2.106.1 with installed stack commands and GitHub authentication,
  .NET SDK 11.0.101. `eval "$(fnm env --shell bash)"; fnm use 24` activates installed Node
  24.21.0 and Yarn 1.22.22. No package install is needed; no package.json/Yarn project exists.
- Only configured remote: `origin`, `https://github.com/moeller-projects/reviewforge.git`.
  `remote.pushDefault` is unset and was not changed. Confirm the push destination before submission.

### Preflight and rulings

- Ruling: the linked ledger did not exist — create this record before tracking new work —
  historical completion evidence must not be reconstructed from planning prose.
- Ruling: the index claimed Plan 05 coverage success, but the current base still has
  `PersistenceOptions.QueueMode = QueueMode.Memory` and the mode switch — qualify the index as
  historical evidence, not current implementation — reusing earlier queue work without review
  could miss the newly required claimed-before-shell status regression.
- Ruling: suggested `cleanup/01-docs` is reserved by historical shared gh-stack metadata
  (stack 108; local branches absent). PR 89 is closed, not merged. Old commit objects are
  available, but are not implementation on this base — create new local stack `cleanup/docs`
  off `main`; leave old catalogs/PRs untouched — later layers need noncolliding names.
- Ruling: Plan 01 requires separately authorized Aspire startup evidence — implement its docs
  slice now and preserve both configuration files — Plan 01 remains partial until the config
  decision is validated; do not make independent work depend on that startup gate.
- Stack constraint: after Plan 02, `gh stack trunk` reported `main` is checked out in another
  worktree and left this checkout unchanged. `gh stack init` cannot
  start a second stack while `cleanup/config-warnings` belongs to the existing stack. Do not steal
  the main checkout or nest the standalone queue stack under docs; a separate authorized checkout
  or approved stack restructuring is needed before starting Plan 05 here.
- Cross-plan order retained: 05 → 06, plus independent 07, then
  08a → 08r → operator drain → 08b → 09b → required 09c. 04 does not block this path.
  10a is independent; 10b requires 08b, 09c and representative retained success-only data.
- Current package baseline matches Plan 04: Microsoft.Extensions.AI 11.1.0, OpenAI 2.15.0.
  General docs cannot establish exact binary/wire parity.

### Requirements and execution gates

| Unit | Current disposition / remaining requirement |
|---|---|
| 01 | Docs slice implemented below; Aspire consolidation/startup remains gated. |
| 02 | Not implemented on base; retain legacy-key ignored-default guarantees while removing warnings and audit IDs. |
| 03 | Operator must recheck initial migration deployment before baseline edits; otherwise use forward migration. Preserve RunExecutions and reclaim regressions. |
| 04 | Exact package graph, factory wire/usage/retry parity and authorized provider smoke evidence required; bounded unused-member cleanup is the alternative. |
| 05 | Not implemented on current base; historical queue commits require review, including claimed-before-shell visibility and paired queue/initializer fixtures. |
| 06 | Requires 05; per-attempt queue renew/ack fencing, atomic PR ownership hand-off, sticky fail-closed false/exception/expiry and stale-finally regressions required. |
| 07 | Independent; migrate real homoglyph service fixture, shared test fixer and deployed allowlist references together. |
| 08a | Requires 06 + 07; remove fixit/review writes, keep retired-command exclusions, move identity to Resolve and retain independent global recovery. |
| 08r | Requires 08a; persist resolve-owned immutable pre-push intent and reconcile unknown pushes without retry. |
| 08b | Blocked until deployed 08a/08r, stopped writers, quiescence, export/backup and global evidence-backed drain/disposition. |
| 09b | Requires 06 + 08b; one Core writer must preserve original-attempt provenance, owned updates, independent audit IO and Unknown outcomes. |
| 09c | Required after 09b; draft-first, mandatory partial verification, Verified default, pinned Manual migration, neutral withheld-only votes, common manual voting and optional frozen counts-only summary. |
| 10a | Independent; success/failure-classified acquisition telemetry, meaningful listener tests and retained metric queries/sink identification required. |
| 10b | Blocked until behavior prerequisites and representative successful samples support both reuse/latency thresholds; retain pool/reaper controls meanwhile. |
| 11a | Already present in AGENTS/README; no reimplementation or threshold change. |
| 11b | Independent; only targeted-fetch/trivial-diff switches; preserve all deferred operational/tuning keys and explicit authorization flags. |

All layers retain ports/adapters, skipped-run nonpersistence, 95% production coverage, no transcripts,
independent execution completion, original comment watermarks and claim/head/CAS publication guards.
Schema work needs fresh/populated/repeated-startup and appropriate disposable recovery coverage.
Windows and Ubuntu evidence remain distinct from local inspection.

### Execution

#### 01 — maintained documentation (`cleanup/docs`)

Implemented:

- Removed four superseded execution/research/follow-up documents after reading them.
- Preserved browser, touch/assistive-technology, live submission/publication, price-fetch and
  calculator limitations in the maintained dashboard guide, without resurrecting backend pricing.
- Corrected README/AGENTS editing paths, Service security/UI layout, config-section inventory,
  MCP resolution tool and stage-name references; kept still-live profiling and queue behavior.
- Replaced the inbound Dashboard README link; retained review-prompt and policy audit documents.
- Left both Aspire configs unchanged pending authorized startup validation.

Evidence: `git diff --check` passed; live README/AGENTS/docs/src searches found no stale deleted-file
references or the four targeted stale path/stage strings. Full solution build/test and dashboard JS
verification subsequently passed; they do not prove Aspire startup or browser/live-service behavior.
Review: independent documentation review approved the slice with two minor findings; both corrected.
Changed prose references from unstable stage number 11 to `commit-fixes` and omitted the
machine-specific absolute worktree path from the committed ledger.

#### 02 — config warning/audit cleanup (`cleanup/config-warnings`)

Implemented and green on the passing test run below:

- Removed the one-release warnings for ignored `RepoReadTools:Grep*` and `Review:Sharding` keys.
  The options test still asserts that legacy values do not override the `Review` defaults.
- Removed stale README guidance for those warnings and the moved enrichment key.
- Removed audit ticket identifiers from live source comments and README; retained functional prose.
  `CollectingLoggerProvider` remains because Service tests still use it.

Static evidence: `git diff --check` passed; `git grep -nE 'P[0-9]-[0-9]+|OBS-[0-9]+' -- src README.md AGENTS.md docs`
returned no matches; `git grep -n 'Sharding|RepoReadTools:Grep' -- src README.md` returned no matches.
The regression test was edited before the implementation. A passing run was observed below, but
no red run was authorized before the implementation; therefore the full TDD red/green cycle remains
unproven. Independent static review approved with no findings.

### Verification

- `dotnet restore ReviewForge.slnx --locked-mode` — passed.
- `dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror` — passed,
  zero warnings/errors.
- Release tests with `--no-build --no-restore -p:CollectCoverage=true` passed for Core,
  Infrastructure, Service and Architecture; line coverage: Core 95.95%, Infrastructure 95.86%,
  Service 97.68%.
- With fnm Node 24.21.0: `node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs` passed.
- Yarn 1.22.22 is available through fnm, but no `package.json`/Yarn lock exists; no JS dependency
  installation was needed or run.
- Not run: Aspire startup, browser/assistive-technology checks, live Azure DevOps/provider calls,
  deployment config/migration inventory, production database drain, checkout observation, or deployment.
  No push, new PR, or merge was performed.
- Historical gh-stack entries and commit objects are not current implementation or authorization.

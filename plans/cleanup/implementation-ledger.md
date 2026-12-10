# Cleanup implementation ledger

## Scope and authorization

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

## Preflight and rulings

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

## Requirements and execution gates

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

## Execution

### 01 — maintained documentation (`cleanup/docs`)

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

### 02 — config warning/audit cleanup (`cleanup/config-warnings`)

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

## Verification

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

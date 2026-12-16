# Execution plan: wave-one and wave-two component refactoring

Status: all ten candidates implemented and committed, with individual and integrated static
review approvals. See the [execution ledger](large-component-refactoring-progress.md) for evidence
and verification limits. The user selected layout A: one stack with ten candidate layers.
Subsequently authorized locked restore, Release build, .NET coverage gates and fnm-managed
JavaScript tests passed locally on Windows after two test-only corrections.
Audience: the maintainer approving the work and the agent executing it.

## Goal and boundaries

Refactor the ten candidates into focused components or named phases while preserving
observable behavior, public facades, client contracts, and safety boundaries.

Include callers, DI, fixtures, and meaningful tests in each candidate's change. Exclude the
selective backlog (`SqliteFindingStore`, endpoint registration, and `DiffIndex`), feature work,
new packages/options/schemas, blanket interface extraction, and arbitrary line-count targets.

Base: `chore/read-discovery-sweep-worker`, inspected at `13614eb2`. Do not silently substitute
`main` or advance this base while implementing. If it changes, assess the difference explicitly.

## Stack topology — approval required

The request says both “init a stack” and “a new stack per candidate.” Those correspond to
two different gh-stack layouts:

- **A: one stack, ten candidate layers (recommended).** One candidate per branch/PR, all ten
  under the same refactoring effort. Each PR targets its preceding layer. The top contains the
  integrated result, and lower-layer corrections use gh-stack's upstack rebase.
- **B: ten independent stacks.** One stack and candidate branch per concern, each rooted at
  `chore/read-discovery-sweep-worker`. This follows “stack per candidate” literally. Candidate
  changes cannot depend on another candidate's new internals. Verify their combined result
  separately on a disposable local integration branch; do not merge that branch into the base.

Do not create both layouts. No stack metadata has been changed while drafting this plan.

### Candidate branch ownership

Use the existing branch for candidate C1, avoiding a rename or an unnecessary documentation-only
PR. The analysis and this plan belong there too. Preserve and checkpoint those documentation
changes before starting another candidate; never carry them into unrelated branches.

| Candidate | Branch | A: parent | B: parent |
|---|---|---|---|
| C1 publication | `refactor/extract-large-components` | requested base | requested base |
| C2 worker | `refactor/components/02-worker` | C1 | requested base |
| C3 drafts | `refactor/components/03-drafts` | C2 | requested base |
| C4 repository search | `refactor/components/04-repository-search` | C3 | requested base |
| C5 edit sessions | `refactor/components/05-edit-sessions` | C4 | requested base |
| C6 native agent | `refactor/components/06-native-agent` | C5 | requested base |
| C7 trace encoding | `refactor/components/07-trace-encoding` | C6 | requested base |
| C8 checkout eviction | `refactor/components/08-checkout-eviction` | C7 | requested base |
| C9 verification | `refactor/components/09-verification` | C8 | requested base |
| C10 run details | `refactor/components/10-run-details` | C9 | requested base |

### gh-stack operations after approval

Installed: gh-stack `0.2.0`; Git `2.56.1.windows.2`; GitHub CLI authentication is available.
The current branch is not in a local stack (`gh stack view --json` returned exit 2).
The checkout is an existing harness-managed linked worktree; create no extra worktree by default.

Both layouts begin, from the current branch, with:

```bash
# Local configuration only; gh-stack init itself enables rerere.
git config --local rerere.enabled true
gh stack init --base chore/read-discovery-sweep-worker refactor/extract-large-components
gh stack view --json
```

Checkpoint only the named analysis/plan/index files on C1, then implement C1 there.
After a candidate is committed, reviewed, and its authorized checks have passed:

```bash
# Layout A: create the next layer from the current completed top.
gh stack add refactor/components/02-worker

# OR layout B: create another independent stack from the original base.
gh stack init --base chore/read-discovery-sweep-worker refactor/components/02-worker
```

Repeat with the exact branch names in the table. Create branches as their work starts rather
than editing all candidates on one branch and splitting afterward. Run `gh stack view --json`
after every mutation and confirm the trunk, current branch, parent relationships, and rebase state.

For A, make lower-layer corrections on their owning branch, then use:

```bash
gh stack rebase --upstack --no-trunk --remote origin
```

`--no-trunk` prevents fetching/rebasing onto an unintended newer base. Inspect worktree ownership
before navigation/rebases; do not switch or mutate another occupied branch opportunistically.
Stop on conflicts and follow gh-stack's recorded recovery location and continue/abort workflow.

`origin` is the only configured remote, at `https://github.com/moeller-projects/reviewforge.git`.
`remote.pushDefault` is unset. Do not change that policy; supply `--remote origin` to supported
remote operations. This plan authorizes no push, PR submission, sync, merge, or branch deletion.
If publication is later approved, submit drafts with `gh stack submit --auto --remote origin`,
link every created PR to the harness immediately afterward, and confirm the resulting stack(s).
If GitHub stacked PRs are unavailable, report the limitation rather than silently change topology.

## Preflight gate P0

Complete before production edits:

1. Confirm A or B and the approved base. Inspect status and stack/worktree ownership again.
   Current pending files are the analysis report, documentation index, and this execution plan;
   preserve them. Any new unrelated change is not ours to stage, move, or discard.
2. Confirm separate permission for restore, build, .NET tests, and dashboard JavaScript tests.
   Refactoring permission alone is not test/build permission. Until then, evidence is
   `not run — not authorized`, not a green baseline.
3. Read the affected contracts and full source/test paths for the next candidate. Record the
   exact candidate base SHA, changed paths, immutable behaviors, and failure/cancellation cases.
4. Check cross-candidate interfaces. Existing public facades remain stable, so there are no
   intended technical dependencies between candidates. Do not introduce a shared helper that
   forces unrelated layers/stacks to migrate together without a recorded ruling.
5. Establish the authorized baseline. If it fails, stop and distinguish pre-existing failure
   from the proposed change; do not silently proceed on a known-red baseline.

P0 is done when topology/base/ownership are recorded, documentation is preserved on its owner,
and verification is either executed successfully or explicitly recorded as unauthorized.
Candidate size estimates below are provisional and exclude unresolved environment/setup work.

## Candidate tasks

Every task is one vertical, behavior-preserving slice: production extraction, caller/DI migration,
tests, review, and its verification evidence ship together. Sizes are relative (M/L), all with
**low estimate reliability** until baseline execution and detailed per-task test inspection.
All candidates depend on P0. Candidate numbers are execution preferences, not hidden API dependencies.

| Task | Size | Concrete change and candidate-specific completion condition | Main verification surfaces |
|---|---|---|---|
| **C1 PublishFindingsStage** | L | Extract pure target planning and finding post/reply execution; keep summary/vote as named completion methods unless another component is justified. The stage shows the phases without losing legacy/semantic dedupe, reopened-thread reconciliation, concurrency cap, successful-write audit, or summary-after-findings ordering. | Core publication cases in `PipelineTests.cs`, `AutoFixPublishTests.cs`, comparison tests, and external-write boundary tests; Service pipeline composition. |
| **C2 ReviewWorker** | L | Keep consumer-group management/queue iteration in the hosted worker. Extract one attempt-local lifecycle owner with preflight/execution/completion/cleanup methods. Heartbeat/context/claim flags/tokens are per attempt, not singleton state. Finalized-result authority, failed-preflight non-acknowledgement, gate-skip non-persistence, and exact-owner cleanup remain covered. | `ReviewWorkerTests.cs`, lease-lifetime, execution-reclaim, finalized-reclaim, durable-restart, observation, and trace-lifecycle suites. |
| **C3 DraftReviewService + DraftFindingPublisher** | L | Extract query projection and comparison-refresh operations behind the existing facade. Separate batch preparation from one finding's publication attempt, keeping intent/external-started/confirmation/cleanup together. Legacy publish-all and versioned technician selection remain distinct; comparison precedes intent; unknown writes never replay automatically. | Draft service, comparison/publication, technician endpoint, observation, and MCP suites. |
| **C4 RepoReadTools** | M | Extract safe enumeration and bounded scanning behind the same tool facade. Keep regex/reference semantics and formatting separate, with per-call state and the existing streaming-read seam. Preserve guard checks, cancellation, budget-edge behavior, changed-file handling, and response markers exactly. | `RepoReadToolsTests.cs`, agent tool-binding, reference/enrichment tests; filesystem cases on Windows/Linux. |
| **C5 HashLineEditor** | L | Extract snapshot/content mechanics and session-coordinate tracking. Leave guarded direct IO and writable-set enforcement in the editor; keep `LineEditEngine` authoritative for edit resolution. Test byte-exact reverts, original snapshots, hash reuse/invalidation, mixed endings, session shifts, atomicity, and failed-write cleanup without retaining obsolete private helpers solely for tests. | `HashLineEditorTests.cs`, `ResolveStageBoundaryTests.cs`, apply/verification boundaries, and architecture tests. |
| **C6 NativeReviewAgent** | M | Extract concrete tool-set construction and usage/middleware implementation. Keep request validation and pass execution at the facade. Preserve tool permissions for all four profiles, middleware ordering, streaming/nonstreaming usage, verifier repair, trace isolation, and model-tier routing. | Agent-loop, session-history, token diagnostics, verification-agent, Resolve boundary, and agent-trace suites; `AgentFactory` composition. |
| **C7 FileAgentTraceWriter** | M | Extract bounded JSON/Markdown encoding as a concrete codec. Keep filesystem authorization, publication, read validation, quotas/retention, and one shared lock in the writer unless a second real responsibility still warrants extraction. Output metadata, chronological truncation, permissions, no-overwrite and partial-pair behavior stay unchanged. | Trace-writer, trace options/startup, endpoint, and lifecycle suites; Windows/Linux filesystem behavior. |
| **C8 CheckoutEvictionExecutor** | M | Split private, pooled-per-repository, and global-budget passes into named operations with invocation-local accounting. Reuse policy, lease store, and size cache. Preserve age/free-lease rules, missing-root behavior, failed-deletion survivors, cross-repository LRU, counts, and bytes. | `RepoCheckoutPoolTests.cs`, eviction-policy tests, and `CheckoutEvictionWorkerTests.cs`. |
| **C9 VerifyFindingsStage** | M | Extract evidence preparation and verdict application; retain stage orchestration and failure policy. Keep ordinary fail-open versus draft strict behavior explicit, along with deterministic/trivial skips, abstentions, missing/malformed verdicts, suggestion removal, likelihood, and interrupted-run observation evidence. | `PipelineTests/VerifyFindingsStageTests.cs`, verification-agent, observation, and pipeline-definition suites. |
| **C10 RunDetail** | L | Extract run-local publication state: frozen confirmation, unknown IDs, and reconciliation outcomes. Reuse `FindingWorkspaceState` for drafts/result reconciliation. Keep route generation, cancellation, refresh, and authentication at the page. Preserve unsaved work, late-response rejection, chunk fairness, no automatic retries, navigation warnings, and focus return. | `RunDetailPageTests.cs`, affected dashboard state/component tests and JavaScript tests; authorized browser smoke checks. |

Each task also satisfies the common completion gate below. A new named type is not proof of
completion if it merely relocates the original long method and its mixed responsibilities.

## Execution loop for every candidate

1. Check out the owner and record its full diff base. Map every caller/test/DI touch point.
2. Write or strengthen missing characterization assertions before changing production code.
   Existing-behavior characterizations should pass before extraction; do not invent behavior
   changes just to force a failing test. For a genuinely missing component contract, observe
   the intended failing test first when authorized, then implement the smallest extraction.
3. Extract one responsibility at a time; update all in-scope construction/call sites immediately.
   Prefer internal concrete components and existing ports. Do not add compatibility constructors,
   generic frameworks, fallback behavior, or a new direct-IO exception.
4. Rebuild the changed production/test projects under the granted build permission before
   running tests; never use `--no-build` against stale assemblies. Run authorized focused tests,
   then the affected project's coverage-gated suite. A failing assertion, runtime-DI failure,
   coverage breach, or unresolved important finding blocks the
   candidate's completion. Do not hide a failure by excluding moved application code.
5. Review the complete candidate diff, not just its last commit. Obtain a fresh-context review
   covering contract preservation, state lifetimes, boundaries, and unnecessary abstraction.
   Fix important findings in the owner branch and re-check. Record any non-independent review.
6. Commit only named candidate-owned files using Conventional Commits. Record the SHA(s),
   source/base range, review result, executed commands/results, and unrun checks in the execution
   ledger owned by the planning/C1 branch. In A, update that owner and replay affected upstack
   branches before proceeding; in B, do not propagate C1 code into independent candidates.

Use a single implementing agent and sequential candidate work initially. Related callers and tests
are not independent parallel tasks. Fresh reviews can be delegated; no parallel writers on the
same checkout or worktree creation is assumed by this plan.

## Dependencies and critical path

- **Hard gate:** P0 before every candidate; every candidate's implementation, review, and
  authorized verification before its completion; all ten before final integrated review.
- **Layout A history dependency:** C1 → C2 → C3 → C4 → C5 → C6 → C7 → C8 → C9 → C10.
  This is review/history ordering, not permission to change public interfaces upstack.
- **Technical ordering preferences:** C4/C5 before C6 to settle read/edit internals first;
  C6 before C9 to settle agent construction; C3 before C10 to settle server boundaries first.
  These are not blockers while facades remain stable.
- **Critical path under sequential execution:** P0 → C1…C10 → combined verification → final review.
  In B, candidate histories stay independent, but the chosen single-implementer schedule remains serial.

## Verification and release gates

These commands are planned, **not executed**. Obtain the relevant operation permissions first;
`--no-build` and `--no-restore` avoid treating permission for tests as permission for setup.

```bash
dotnet restore ReviewForge.slnx --locked-mode
dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror

# Run the affected project(s) per candidate; run all production/architecture projects at the final gate.
dotnet test tests/ReviewForge.Core.Tests --no-build --no-restore --configuration Release -p:CollectCoverage=true
dotnet test tests/ReviewForge.Infrastructure.Tests --no-build --no-restore --configuration Release -p:CollectCoverage=true
dotnet test tests/ReviewForge.Service.Tests --no-build --no-restore --configuration Release -p:CollectCoverage=true
dotnet test tests/ReviewForge.Architecture.Tests --no-build --no-restore --configuration Release

node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs
```

Common candidate completion gate:

- Facades, tool schemas, REST/MCP routes, approvals, host-write protocols, model routing,
  persistence semantics, and existing optional-feature defaults remain unchanged.
- Affected callers, construction, registrations, fixtures, and tests are migrated together.
  No dangling references or obsolete production members remain just to satisfy coverage.
- Production-code test projects retain their own ≥95% line-coverage gates. Architecture
  tests remain the existing explicit exception; no new coverage exclusions.
- No pooled checkout can become writable; Resolve edits stay private and authorized.
  Claims, queue-attempt fencing, bounded independent audit/failure writes, and durable execution
  completion remain separate from diagnostic/trace success.
- Review is clear of unresolved important findings. Authorized checks have fresh evidence;
  unauthorized checks are explicitly unverified rather than represented as passing.

Final gate: test the combined ten-candidate state (top branch in A, local integration-check
branch in B), perform a fresh whole-change review, and fix findings on their candidate owners.
Use Windows/Linux CI for filesystem-sensitive coverage once publication is authorized. Browser
checks require explicit authorization; do not submit real reviews/Resolve operations against ADO
as a smoke test. No push, merge, or cleanup is implied by a green local suite.

## Open decisions and risks

- **U1 — resolved by user:** layout A, one stack with ten candidate layers.
- **U2 — resolved by user:** restore/build/.NET/JavaScript tests authorized and executed.
  See the ledger for the passing integrated Windows results; browser/live-host work stays opt-in.
- **U3 — owner: executing agent:** establish SDK/tool availability and baseline state only under
  the granted permissions; stop for a known-red baseline or unavailable prerequisite.
- **U4 — owner: executing agent, at publication:** confirm GitHub stacked-PR availability.
  Authentication and an installed extension do not prove repository support.
- Highest-risk slices are worker ownership/cleanup, both publication protocols, and editor
  snapshot/revert safety. Keep their invariants together rather than optimize for smallest files.
- Filesystem symlink/permission branches can behave differently across operating systems;
  a local Windows result alone does not establish Linux coverage.

Implementation, static review and authorized integrated Windows verification are complete.
Linux CI, browser/live-host work and publication remain separate verification/permission boundaries.
The execution ledger, Git history and candidate-owned reviews are the continuation record.

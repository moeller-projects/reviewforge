# Discovery refactoring progress

## Approved scope

Baseline: `6a9fbb92` on `chore/read-discovery-sweep-worker` (existing harness-managed linked worktree).

- Relevant PRs by allowlisted creators get normal reviews; other creators get drafts.
- `AllowAllCreators=true` selects normal reviews for everyone.
- Verification controls stage inclusion only, for both normal and draft reviews.
- Share pure basic routing between discovery and the read-only dashboard.
- Extract candidate evaluation, scheduling and optional warmup; move recovery paging into the existing recovery service.
- Preserve recovery ordering, per-sweep budgets, claim/track/enqueue atomicity and rollback, cancellation, skip precedence, report contracts, draft coverage separation and Resolve authorization.
- No new schemas, dependencies, generic pipelines or interfaces.

## Verification permissions

During the initial refactor, builds, tests, restores and installs were not authorized and were not run.
For the F1 follow-up below, the user explicitly authorized coverage-gated tests, restore and build.
No push is authorized as part of this follow-up.

## Tasks

| Task | Status | Review / evidence |
|---|---|---|
| T1 Optional draft verification across all clients | Done (`2217ce70`) | Fresh reviewer approved the staged 19-file slice; builds/tests not authorized |
| T2 Shared routing and dashboard agreement | Done (`b1751afb`); integrated via evaluator | Fresh scoped reviewer: no defects; added false/unknown-comment draft coverage after review note |
| T3 Candidate evaluator extraction | Done | Scoped and integrated independent reviews found no defects; runtime checks not authorized |
| T4 Scheduler extraction | Done | Scoped and integrated independent reviews found no defects; sweep-level concurrency/throwing-enqueue tests retained |
| T5 Warmup/recovery extraction and coordinator | Done; recovery paging committed (`0fc351a6`) | Scoped and integrated independent reviews found no defects |
| T6 Whole-change review and verification accounting | Done locally on Windows in the F1 follow-up | Debug/Release builds and full coverage-gated suites passed; dashboard JavaScript suite passed under Node 24 |

## Preflight and rulings

- Existing `DiscoveryService.RunSweepAsync` and `LatestCompletedSweep` stay the facade used by the worker, endpoint and dashboard worklist.
- Keep manual REST/MCP submission through `RunSubmissionService`; the discovery scheduler relocates existing discovery scheduling rather than redesigning the manual path.
- T2's pure Core policy and dashboard tests can be prepared while T1 updates separate files. DiscoveryService integration waits until T1 completes; no overlapping writes.
- Retain the capability endpoint response shape; verification-off does not make drafts unavailable.
- Ruling: wire T3/T4/T5 together in one constructor/caller migration commit, after independent component reviews. Splitting the facade dependency change would otherwise leave intermediate commits with invalid constructors or introduce throwaway compatibility overloads. Cost: one larger but coherent extraction commit.
- Removed `DiscoveryRules.MaxEnqueues` with its obsolete default-value test: queue budgets now belong solely to the scheduler's per-sweep batch. The supported `Discovery:MaxEnqueuesPerSweep` option is unchanged.
- Removed the obsolete creator-exclusion metric branch: creators now select a review kind instead of producing that skip reason.

## Reviews

- Shared policy/dashboard scoped review: no concrete defects. Expanded the policy regression to cover false/unknown new-comment evidence for drafts after the review's test-gap note.
- Evaluator/scheduler/warmup scoped review: no concrete defects; noted that facade-level concurrency, throwing-enqueue and warmup regressions must remain in place.
- Recovery paging scoped review: no concrete defects; new test covers 101 busy PRs across the page boundary.
- T1 optional-verification review: approved; no remaining client availability gate, altered enabled-verifier failure policy or auth regression found. Reviewed staged fingerprint `a1caf2a234ed1ac6a30999233393de0caf615a43` before extraction.
- Final integrated whole-change review: one fresh-context round, verdict approve, no blocker/major findings in routing, optional verification, extraction, DI or constructor migration. F1 (minor): README still required verification in two places. Confirmed and corrected both passages; no further code change was needed.
- Final read-only checks: `git diff --cached --check` passed; `dangling-refs.py --base 6a9fbb92 --worktree` found no dangling references. Compilation, runtime DI, test outcomes, browser behavior and coverage remain unverified because builds/tests/restores were not authorized.
- The initial static round left no known findings; a subsequent branch review identified the draft-completion race addressed below. No push performed.

## F1 follow-up: execution-time draft coverage

The later review found that completion between discovery assessment and claim acquisition could
queue a redundant draft. `ReviewGateStage` now queries successful draft coverage for the freshly
fetched PR head while the worker holds its claim, before `BeginDraftRun`. Manual drafts bypass
this lookup; ordinary-review gating, draft-PR rejection, cancellation and store-error propagation
remain intact. The early discovery query is still an optimization, not the final guard.

Regression evidence:

- The Service regression first failed on the intended skip assertion, with the other boundary
  cases passing. After the fix, the same filtered command passed.
- The regression inserts completion after candidate assessment, changes queued versus fetched
  heads, and asserts no new shell or reasoning result on skip. Manual, different-head, failed,
  incomplete and ordinary-review records still allow a draft.
- Core tests cover manual exemption (including draft PRs), draft-PR rejection before lookup,
  store failure propagation and cancellation. The shared fake protects concurrent lookup reads.
- A fresh-context fix review approved the source, constructor migrations, wiring and regressions
  with no findings. Its static-only scope did not replace the executed tests below.

Authorized verification, all successful:

- `dotnet restore --locked-mode`
- `dotnet build --no-restore -v minimal`
- `dotnet test --no-build --no-restore -p:CollectCoverage=true -v minimal`
- `dotnet build --no-restore --configuration Release -warnaserror -v minimal`
- `dotnet test --no-build --no-restore --configuration Release -p:CollectCoverage=true -v minimal`
- `node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs` using the installed Node 24 runtime
- Whitespace and dangling-reference checks passed.

All production-code test assemblies passed their own 95% line-coverage gates in both configurations.
Validation is local Windows evidence; Linux CI and live browser/ADO operation were not exercised.
No unresolved review findings and no push performed.

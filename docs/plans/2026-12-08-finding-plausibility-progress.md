# Finding likelihood execution ledger

For maintainers tracing likelihood-policy decisions. This is an implementation record, not
an operator runbook or current test report. The informational design supersedes the routing
implementation preserved below. Use [review behavior](../reviews.md#likelihood) for the
supported contract; verify the current checkout separately.

## Current scope: informational MVP

The confirmed refactoring supersedes the routing implementation recorded below.
Likelihood is assigned in the existing verification call and retained as evidence, not policy.

1. Implemented — remove routing options, validation, wiring, publication/voting/triage/fix
   branches, edge-case summary/template, and default draft deferral. These production paths
   match `origin/main` again.
2. Implemented — always request grades during verification; preserve the original validity
   instructions and remove conditional-validity prompt composition. Missing evidence still
   requires abstention; effective controls can disprove a finding.
3. Implemented — ordinary finding comments display known likelihood labels only. Dashboard
   evidence retains likelihood and trigger. Persistence, API fields, and numeric enum values
   remain compatible; fix-specific comments are unchanged.
4. Implemented — replace routing tests with informational-label, publication/vote/persistence,
   triage, fix-eligibility and decision-default regressions; update README configuration and semantics.

Static reference searches find no remaining policy options, composition switches, or label
flags in source/tests. A focused `git diff --exit-code origin/main` confirms the restored
policy, configuration, original validity template, summary template and decision-default
paths are unchanged from the base. Independent read-only whole-branch review approved the
initial MVP before the independent grading revision below, including publication regressions,
strict template callers, and persisted defaults.

Final verification (explicitly authorized after implementation):
- `dotnet restore ReviewForge.slnx` passed with SDK 11.0.100.
- `dotnet build ReviewForge.slnx --no-restore` passed with zero warnings and errors.
- The first full run exposed an unchanged-abstention identity regression: assigning an
  Unknown grade cloned the original finding. Preserve the instance when likelihood and
  trigger are unchanged; the existing identity assertions remain intact.
- Focused verifier regressions passed after the fix.
- `dotnet test ReviewForge.slnx --no-restore --no-build -p:CollectCoverage=true` then passed
  across all test projects. Line coverage: Core 95.57%, Infrastructure 95.47%, Service 97.69%;
  all production coverage gates passed. Architecture remains exempt.
- `git diff --check` passed. The local restore regenerated ASP.NET assets as 11.0.0; reverted
  only that generated change to preserve the existing CI SDK's 11.0.1 lockfile.
- Real-model grading quality and ADO rendering remain unverified.
Unrelated dependency-lock and worker-test commits are preserved.

### Confirmed revision: grade independently of verification

Ruling: `Unverified / Theoretical` is valid when the failure mechanism is understood but
caller reachability alone is unproven. Unclear mechanisms stay Unknown; disproven issues
remain rejected without a grade. Expected/Plausible still require confirmation. This
supersedes the initial MVP's confirmed-only grading interpretation, without changing validity rules.

Implemented — prompt, parser, accepted-finding assignment, observation evidence, telemetry
expectations, dashboard regression, and README now reflect independent grading. The counter
includes all retained verdicts, including unverified Unknown grades. Added stage regressions
for ordinary and strict-draft abstentions, suggestion preservation, and serialized evidence.
Restore, build and the complete coverage-gated test suite passed after the identity fix
recorded above. Model evaluations remain unrun; workflow policies are unchanged.

## Historical routing implementation (superseded)

The prior tasks, test results and rollout rulings below describe the old implementation,
not verification of the current MVP refactoring.

## Scope and rulings
Implement the supplied 2026-12-08 plan: shadow grading, configurable publication routing, dashboard and draft decisions, telemetry, tests and documented rollout. No additional model call or stage. Both switches default off.

- Unknown likelihood remains blocking, including capped low/info findings (fail-open compatibility; optional recommendation deferred).
- Theoretical critical findings remain inline but non-blocking; deterministic homoglyph findings always remain blocking.
- Previously posted theoretical threads are untouched.
- Existing verifier model tier retained; optional per-rule policy deferred until teams request it, as specified by rollout.
- External ADO `<details>` rendering cannot be established by local tests; record as deployment verification gap.

## Workspace
Existing clean harness-managed linked worktree: `C:/Users/Lukasvonlaekkeraicom/.t3/worktrees/reviewforge/t3-889bdbac-5d4ac6ddf82195cd`, branch `feat/finding-plausibility-routing`. Origin/owner: harness; created_at/base: unknown. Preserve workspace.

## Tasks
1. Done — baseline restore/build/tests and shadow grading/model/parser/observations/options/telemetry.
2. Done — publication routing, templates, option validation and wiring.
3. Done — dashboard evidence and draft selection defaults; documentation.
4. Done — whole-branch review and final restore/build/tests; coverage strictly above 95% for each gated SUT. Small commits created; push/PR is the next integration operation against confirmed origin/main.

## Evidence
- Initial worktree clean; .NET SDK 11.0.100 installed.
- Baseline restore, build and all test projects passed before implementation.
- Shadow grading: delegated implementation passed Core tests and 95.57% coverage. Fresh scoped review found confirmed Unknown measurements missing; fixed and regression assertion strengthened.
- Publication routing: new tests first failed on missing constructor interface, then passed all routing cases. Service DTO/component/options/draft tests passed.
- First full verification: restore up-to-date, build zero warnings/errors; all test projects passed with `dotnet test --no-restore --no-build -p:CollectCoverage=true -p:Threshold=95.01`. Coverage: Core 95.59%, Infrastructure 95.47%, Service 97.69%. Architecture project remains exempt.
- Git Bash converted `/p:` arguments on an initial coverage command; reran successfully with `-p:` syntax. No test failure was hidden.
- Additional persistence, comment-escaping, general-comment and clean-vote regressions passed.
- Whole-branch independent review found two suppression bypasses: pre-publication triage writes and theoretical registered fixes producing deferred committed-fix announcements. Both reproduced by new failing tests, then fixed at their shared write/eligibility boundaries; targeted regressions pass. A preamble regression also reproduced and fixed so ADO continues recognizing labeled comments as bot-authored.
- Re-check caught resolved-thread reopening: Fixed/Closed theoretical threads are now protected too, with four red/green regression/narrative-action cases.
- Full coverage run exposed an existing timing race in ReviewWorkerTests: terminal tracker state is published before finally releases the claim. The claim-release assertion failed after the completion assertion passed; isolated rerun passed. The test now waits for both conditions instead of assuming they are atomic. No production worker change.
- Final restore/build and full test suite passed after all production changes. Build: zero warnings/errors. Coverage with threshold 95.01: Core 95.60%, Infrastructure 95.47%, Service 97.69%. `git diff --check` passed.
- Final fresh-context whole-branch review approved with no remaining important findings. External ADO rendering and real-world grading quality are the acknowledged rollout checks.
- Service coverage suite repeated successfully after the worker test synchronization fix (97.69%).
- Commits: `31e89fab` grading, `4c136448` publication/triage, `1adca7b8` automatic-fix eligibility, `a123bc11` options/wiring, `2283f648` dashboard/draft defaults, `db027b7e` worker-test synchronization. Documentation follows separately.
- Base confirmed by origin HEAD and branch point: main at c9c76df2a0401d8b4892421f486c54e97a5dbf2c. Feature and harness worktree preserved for PR review.

## Additional rulings
- Existing draft UI uses Pending/Approved/Rejected/Deferred, not a skip state. Theoretical findings default to an unsaved Deferred selection; persisted human decisions always win and eligibility is unchanged.
- Publication-only `ShowLikelihood` is JSON-ignored so the same adapter/formatter can label routed findings without changing shadow-mode comments or persisted models.
- Drop mode retains history but excludes dropped findings from non-blocking remainder, following the plan's `inline + summaryOnly > blocking` formula.
- Feature options flow through the existing StageCatalog already supplied with VerifyFindingsOptions; no redundant PipelineDefinition or DI parameters needed.
- Routed theoretical findings skip registered automatic fixers (all presentation modes) to avoid hidden edits and announcement reconciliation bypassing suppression. This historical note predates cleanup Plan 08a, which retired `/fixit` and its review-side agent path.
- Triage protects all existing theoretical threads before writes, including Fixed/Closed regressions; effective actions still determine unanswered human questions. Full-set dedupe/regression evidence remains intact, but a theoretical grade does not reopen a suppressed report.
- Theoretical policy is shared through PlausibilityOptions.IsTheoretical across publication, triage and auto-fix; this avoids inconsistent suppression at connected write paths.

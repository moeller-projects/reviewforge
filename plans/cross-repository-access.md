# Cross-repository access execution ledger

## Confirmed requirements
Opt-in, disabled by default. Discover all repositories readable by the service identity across its current organization. Download all default-branch heads in the background, refresh discovery and heads hourly, and synchronize changed heads. No disk budget or size-based eviction. Exclude the current PR repository from external listing and direct access. Offer repository selection, grep, and file reads to Review/drafts, verification, Resolve triage and edit agents. External repositories remain read-only and supporting context only: external consumers alone cannot justify a finding. Reuse path/secret guards and existing search/read budgets. Each call sees the newest completed snapshot, atomically, not a run-pinned snapshot. Identify branch/commit/freshness; retain explicitly stale copies after transient failures without an age cutoff. Initial failures and confirmed revoked access are unavailable. Background sync does not gate runs. Retire superseded snapshots after active calls finish.

## Workspace and authorization
- Existing clean, harness-owned linked worktree: C:/Users/Lukasvonlaekkeraicom/.t3/worktrees/reviewforge/t3-96ffcf60-27d04a0fe287b476
- Branch: feat/cross-repo-code-access; origin: https://github.com/moeller-projects/reviewforge.git
- Confirmed base: origin/main at 423e580b4447022cebaa1e044ca4387df9acc31d (HEAD matched this before implementation).
- Provenance: existing harness worktree; creation timestamp/base not recorded; preserve workspace.
- User authorizes implementation, small Conventional Commits, restore/build/all tests at the end, push and PR only when all green.
- Baseline and per-slice execution deferred to respect final-only restore/build/test request. Write tests before implementations; do not claim observed red/green until final verification.

## Tasks
1. Repository discovery port, ADO inventory adapter, shared fake, focused inventory tests.
2. Default-branch cache with immutable per-call snapshots, stale/authorization/failure behavior, guarded tools, unit tests.
3. Agent and Service opt-in/background integration; profile and configuration tests.
4. Prompts/contracts/operator docs; final whole-branch review and fixes.
5. Final restore, build, all tests with coverage; small commits, publish and create/link PR only if green.

## Preflight rulings
- Cache storage must be separate from ordinary checkout eviction; no implicit Workspace.Checkout disk/age budget applies.
- Every tool invocation pins only its own immutable snapshot; updates must not mutate a live read.
- Repository inventory failures are partial failures, never evidence of deletion/revocation. Only authoritative complete inventory omissions or explicit access-denied results remove access.
- Prompt policy is shared across all profiles, including overridden review instructions; comparison stays tool-free and Resolve writable sets remain unchanged.

## Progress
- Repository discovery, immutable-snapshot cache, scoped read-only tools, all-profile agent wiring, opt-in background Service integration, docs and tests written.
- Final-phase restore: `dotnet restore ReviewForge.slnx` passed.
- Independent review round 1 found F1 (head errors invalidated enumeration), F2 (denials delayed by earlier downloads), F3 (project-GUID/repository-name exclusion). All verified by inspection and addressed with regression tests before build/test execution.
- Ruling F1: identity completeness is independent of head readiness; track authoritative/denied projects and organization-wide denial so unrelated project failures cannot indefinitely preserve revoked access.
- Ruling F2: apply all unavailable/denied transitions before awaiting downloads. Existing per-call leases may finish; new calls cannot acquire denied snapshots.
- Ruling F3: retain canonical project GUID alongside names; exclusion accepts repository GUID aliases or project name/GUID with repository name.
- Cache restart metadata is rebuilt via fresh inventory; stale copies are not re-exposed until that process successfully synchronizes. Mirrors survive restart; orphan snapshot directories are cleaned on later inventory passes. This avoids trusting disk metadata as live authorization.
- Independent review round 2 found rename/error identity exclusion, malformed project identity authority, and an out-of-date mapping assertion. Addressed: PR fetch now returns canonical repository identity, pipeline-bound tools resolve it lazily after fetch (fail closed if unavailable), and cache identity metadata updates independently of sync. Malformed project enumerations are not authoritative. Added regressions and corrected fixture identity.
- First final-suite run exposed the architecture Ports allowlist and an incorrect expected guard message, plus the same stale mapping fixture assertion. Fixed the boundary by keeping lease implementation in Workspaces behind a port interface; approved only the three pure metadata records; asserted the existing `access denied` guard response.
- Final-phase build and complete coverage suite passed after fixes: `dotnet build ReviewForge.slnx --no-restore`; `dotnet test ReviewForge.slnx --no-build --no-restore -p:CollectCoverage=true`. All four test projects passed. Core line coverage 95.56%, Infrastructure 98.69%, Service 97.55%, each above its 95% gate. Build has xUnit cancellation-token analyzer warnings in new tests; no errors. Independent round 3 found project-rename scope matching; addressed below.
- Round 3 F1: canonical project scope regression observed failing (DeniedProjects contained `renamed` rather than project GUID). Reader scopes now use canonical project GUIDs, and cache compares cached ProjectId for denied/authoritative matching. The same regression then passed, covering both rename+403 and rename+authoritative omission during a partial organization inventory.
- Final inline re-review after the round-3 focused fix: no remaining important findings; not independent. No fourth delegate review was started. All findings from the three independent review rounds are addressed; no open important findings remain.
- Final post-fix verification: restore, build (`--no-restore`), and the complete suite (`--no-build --no-restore -p:CollectCoverage=true`) all exited 0. Core 95.56%, Infrastructure 98.69%, Service 97.55% line coverage. Architecture tests passed. No source changes after this verification.
- Commit boundaries: `feat(workspaces): cache organization repository snapshots`; `feat(ado): discover organization default-branch heads`; `feat(reasoning): expose guarded cross-repository context`; `feat(service): synchronize external repositories hourly`; `docs: document cross-repository context rollout`.
- No restore/build/test executions occurred before the final verification phase. Live ADO, deployed storage and live-model behavior not exercised. No application-level disk cap by explicit user choice; old Git history can grow without bound. Cancellation-token analyzer warnings remained in that initial local verification; the CI follow-up below supersedes that status.

## CI follow-up: cancellation-token analyzer errors
- Both PR #125 matrix builds failed before test execution: CI uses `dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror`, promoting xUnit1051 warnings to errors. Missing TRX/coverage reports were downstream symptoms, not failed test assertions.
- Reproduced the exact Release build locally: failed with xUnit1051 errors. Initial verification had incorrectly treated those warnings as non-blocking because it omitted CI's `-warnaserror` flag.
- Fixed only the new tests: pass `TestContext.Current.CancellationToken` through cache, inventory, grep, agent and worker calls; make barrier waits cancellable; link the polling-helper deadline to test cancellation. Explicit cancellation-scenario tokens remain unchanged. No production code, analyzer suppressions, warning policy, or coverage thresholds changed.
- Post-fix locked restore and CI-equivalent Release build passed with zero warnings/errors. The complete Release test suite passed with coverage gates: Core 95.71%, Infrastructure 98.80%, Service 97.59%; architecture tests passed.
- Dashboard JavaScript tests were attempted but could not start because Node.js is unavailable locally. No JavaScript files changed. Remote matrix verification follows the pushed fix.

# Local agent trace implementation ledger

## Authorization and workspace

- User requested implementation of `local-agent-trace-implementation.md`; this approves its local-only, opt-in content-retention exception, snapshot scope, proposed limits, and best-effort diagnostic-write policy. It does not enable tracing in any deployment.
- Existing harness-linked worktree: `C:/Users/Lukasvonlaekkeraicom/.t3/worktrees/reviewforge/t3-20f7da14-e6c426a5617667a9`, branch `investigate/conversation-storage`. Git dir and common dir differ; no superproject. Preserve this harness-owned workspace.
- Initial untracked files are the two documents created in this session: investigation and implementation plan. Preserve both.
- Initial implementation: restore/build/tests were not authorized, so tests were written without execution. The user's follow-up explicitly authorized restore, build, and tests at the end; final evidence below supersedes the original unverified handoff.

## Preflight and rulings

- No framework history-provider replacement is needed: existing characterization tests already prove retention and isolate sessions. Export the existing history only in `RunCoreAsync`.
- Ruling: projected-document byte admission and Markdown/JSON consistency belong in the file writer, while Core projection applies fixed traversal/message/string bounds. The writer may shrink the same projection before serializing both views. This keeps filesystem and output-format sizing out of the agent lifecycle. Cost if wrong: review truncation/coverage labels carefully.
- Ruling: Core projection uses fixed safety ceilings rather than introducing runtime options in Core. Service configuration still controls actual combined file sizes.
- Ruling: direct `CreateAgent` calls remain untraced; Service-owned passes explicitly supply correlation. No ambient current-run state.

## Tasks

- T01: implemented — AGENTS permits only the explicitly enabled local snapshot exception; config/profiling docs distinguish it from retired database/API transcripts. Independent completion rules preserved.
- T02: characterized — RepoReadTools, ReviewTools, TriageTools, HashLineEditor registered tools return strings; provider call arguments are dictionaries/JsonElement. Existing history tests cover tool retention/partial history/compaction; new safe-projection tests passed in the final suite.
- T03: implemented — Core projection/port, optional lifecycle writer, Service options/DI/startup, review correlation, JSON/Markdown exports and tests written.
- T04: implemented — verification repair shares a pass, Resolve batches/fix passes have fresh pass IDs, original exceptions/cancellation preserved. Production callers and boundary tests updated.
- T05: implemented; final static review approved — bounded writer, links/permissions, immutable output, UTF-8 byte budget, quota/retention, temp cleanup. Infrastructure child supplied implementation/tests; parent fixed empty-directory retention, existing Unix directory privacy, and forbidden-root aliases. Deterministic write/publication-failure tests added.
- T06: implementation/documentation complete; final independent static review approved. After follow-up authorization, locked restore, build, and full coverage-gated tests passed on Windows; see final verification below.

## Additional rulings

- Omission counts are lower bounds when projection stops without traversing remaining history; unknown values are marked unsupported, never reflected/serialized. Writer byte truncation counts dropped known parts exactly.
- Keep whole content parts during writer admission rather than slicing UTF-8 or emitting invalid JSON. Core already caps individual strings safely; both views derive from the same retained prefix.
- Dedicated Unix trace directories are tightened to 0700 even when pre-existing; Windows inherits the operator-restricted parent ACL. Do not grant the agent new read/write tools.
- Remove empty generated run directories after retention/eviction, avoiding eventual scan-limit exhaustion from empty historical runs.
- No repository-local trace path is offered: all documented paths are outside source/build context, so no additional ignore rule is necessary.
- Restore/build/tests were subsequently authorized and run as recorded below. Publication was separately requested after verification; no live-provider call or deployment enablement was performed.

## Reviews

- Infrastructure implementation supplied by a fresh child in the shared worktree, restricted to writer/tests. Its self-report is not an independent review and made no passing-test claim.
- Parent static review performed on Core/Service lifecycle, filesystem boundaries, and caller/test reach; not independent. `git diff --check` emitted no whitespace diagnostics at the intermediate checkpoint.
- Independent review round 1 returned one major finding F1: lexical forbidden-root comparisons could admit physical workspace targets through configured symlink aliases. Accepted and fixed by rejecting linked workspace/application/web roots and ancestors at startup, with regression tests and operator docs. Cost: enabled tracing requires unlinked configured roots; no change when disabled.
- Added narrow internal write/publication delegates and deterministic disk-full/mid-rename tests. These are test seams only; the public constructor still uses private file IO and non-overwriting moves.
- Independent review round 2: approve, no findings. Covered tracked diff and all untracked production/test files, alias fix, lifecycle/privacy, API/DI and deterministic assertion risks by source inspection. Reviewer did not run restore/build/tests/coverage.

## Original handoff (superseded by authorized verification below)

- Plan implementation exists in the current worktree; tracing remains disabled by default and has not been enabled in a deployment.
- Final runtime verification status: **unverified**. Restore/build, targeted/full tests, coverage gates, Windows ACL/symlink behavior, and live-provider history have not been executed/validated.
- Static `git diff --check` completed without whitespace diagnostics. Independent review is not a substitute for compilation or execution.
- Tests were authored before their corresponding implementation; RED/GREEN execution was not authorized and is not claimed.
- Remaining risks: trace files retain sensitive allowed content despite redaction; filesystem deadlines are cooperative; Windows ACL restriction is an operator prerequisite; platform symlink tests may skip without privileges. Post-pass export is neither live nor hard-crash-proof.
- No commits, merges, push, or integration/cleanup attempted. Preserve the existing harness-owned worktree and both original plan documents.

## Authorized final verification

- User explicitly requested restore, build, and tests at the very end. Environment: Windows, .NET SDK 11.0.101.
- Initial build exposed test-only compilation errors: target-typed `new()` bound to a `params ChatMessage[]` helper, plus competing `PostAsJsonAsync` extension methods. Fixed the test helper's concrete argument types and explicitly selected the HTTP JSON extension.
- Initial full suite exposed a test fixture issue: its empty diff correctly skipped the agent, so no trace or export warning existed. Added a nontrivial diff and an assertion proving agent invocation; both targeted lifecycle cases then passed. No production change was needed.
- Final code was then verified in order with `dotnet restore --locked-mode`, `dotnet build --no-restore -nologo -v quiet`, and `dotnet test --no-build --no-restore -nologo -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura`. Combined command exited 0.
- Locked restore passed. Final build passed with no reported warnings/errors. Full Core, Infrastructure, Service, and Architecture suites passed; all per-SUT line-coverage gates passed (Core 95.57%, Infrastructure 98.57%, Service 97.55%). Architecture remains the intentional no-coverage-gate exception.
- The later requested reasoning-output default was also verified with a fresh locked restore, build, and the full coverage-gated suite. Both tiers now request `ReasoningOutput.Full` even when effort is omitted; effort inheritance remains unchanged. Updated legacy-option tests assert omitted effort rather than absence of the entire reasoning-options object. That final combined command exited 0 with all suites and coverage gates passing.
- Since that latest successful run, changes are documentation/ledger updates only; no production/test source changed.
- Still not validated: Linux/Unix runtime permission behavior, actual Windows ACL provisioning, capability-dependent link branches where the runner cannot create links, and live-provider reasoning availability. Source content remains sensitive; exports are post-pass and deadlines cooperative.

## Publication handoff

- User requested small Conventional Commits, publication of `investigate/conversation-storage`, and a PR targeting `main`.
- Fetched `origin/main` before committing: it matched the branch starting commit `423e580b`; no unrelated branch commits or rebase were needed. No existing remote branch with this name was found.
- Commit boundaries: safe projection/policy; agent lifecycle/correlation; private file writer; opt-in Service wiring; full reasoning-output default; operator/design/verification documentation.
- Preserve the existing harness-owned worktree for PR feedback. Do not merge or delete branches as part of this publication request.

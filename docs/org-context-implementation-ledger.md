# Organization context implementation ledger

## Scope and workspace

Implement O1–O12 plus missing shared dependency S2 in one PR, per Lukas's explicit override of the original one-task/PR rule. O13 is a documented live rollout, not permission to change deployment settings.

Workspace: existing harness-managed linked worktree `C:/Users/Lukasvonlaekkeraicom/.t3/worktrees/reviewforge/t3-b0ac7fe4-5372c92284fc9131`, branch `feat/org-context-search`; clean at start. Provenance: host-owned, creation time/base unknown; preserve it.

## Preflight rulings

- S2 was absent from the task table and neither separate plan file nor implementation existed here. Lukas subsequently supplied the authoritative S2, including **GrepTreeAsync**, exact GitBlobRead/TreeEntry signatures and budgets. The inferred S2 run was canceled and its edits reconciled to that full contract before O8 integration.
- Core cannot consume Service options. Use a pure Core `OrgContextPolicy`, bound/validated by Service `OrgContextOptions`.
- Existing remote-tip API requires a repository and accepts short branch names. Extend its adapter to initialize a missing bare mirror under the existing mirror lock and accept canonical branch names; then use existing mirror warmup for pinned commit fetching.
- Working-tree updates can partially fail. Never advance the manifest SHA until checkout succeeds; stale entries retain the prior SHA and time. Search candidates are always reread from immutable mirror objects, so moving search trees affect recall, not evidence correctness.
- The process result currently has no output-cap signal. Add an optional `OutputTruncated` flag rather than infer caps from retained string length (UTF-8 truncation and stderr share the cap).
- Ripgrep colon output is ambiguous for filenames containing `:<digits>:`; use JSON lines for unambiguous bounded parsing and drop incomplete records. JSON ignores max-columns, so retain candidate text under the 64 KiB process cap for exact verification and cap only displayed previews at 300 characters. Agent text is reconstructed from pinned blobs, never trusted from process output.
- Mirror directories retain the checkout pool's existing encoded keys; org tree paths use literal safe repository IDs. Changing mirror naming would break sharing.
- EnsureCommitsAsync now repairs missing objects even in non-targeted mode. Existing checkouts can lack freshly warmed commits, and empty bare-mirror bootstraps may not advertise pinned objects to clones; checking only clone success is insufficient.
- Failed removals persist Skipped with no usable SHA, not Stale. Current policy opt-outs also filter tool snapshots before the next sync so an incomplete catalog cannot retain excluded evidence.
- Manifest generation time is not the successful sync time of stale entries. Headers/summary say manifest snapshot time and tool results include each repo's state/last successful sync. This deliberately improves the plan's misleading "heads synced at" wording.
- Reaching ripgrep's per-file five-match cap conservatively marks results truncated, even if exactly five lines matched.
- A single task means one PR, not automatic live rollout. No production config changes.

## Verification authorization

Implementation was initially authorized without test/build/restore execution. Lukas subsequently explicitly approved restore, build and the full test/coverage suite ("yes run it"). Those operations have now been run; results are below. No deployment or live rollout is authorized.

## Progress

- O1: implementation and test source added; paging, partial failures, pure mapper, shared fake, enabled-only DI.
- O2: policy/options, validation tests and disabled shipped config added.
- O3: versioned atomic manifest store, filesystem adapters/fakes/wrappers and test source added.
- O4: planner actions/skip reasons/incomplete-catalog guard/ordering and test source added.
- O5: bounded sync, per-repo checkpoint, cancellation progress save, metrics and test source added.
- O6: enabled-only startup probe/worker/health details, direct and host test source added.
- S2: full authoritative blob/tree/grep APIs, pure covered-policy helpers, real bare-repo test source and shared fake support added. Git helpers live in Analysis, not Ports; architecture allowlist updated for returned value types.
- O7: fixed pure argv builder, bounded JSON parser, optional-evidence errors and test source added. Optional real ripgrep integration passed with installed ripgrep 15.2.0; it skips explicitly if ripgrep is absent on PATH.
- O8: one pin/run, immutable rereads, trust/path guards, own-repo/opt-out exclusion, budgets and test source added.
- O9: review-only registration, conditional system/user guidance, compatibility and prompt-policy test source added.
- O10: optional JSON diagnostics, usage/citations, summary/dashboard and test source added.
- O11: runtime ripgrep package, compose storage note and sizing guidance added. Image not built.
- O12: README/AGENTS security/layout/extension guidance and feature-boundary architecture test source added.
- O13: rollout checklist documented; live rollout not performed.

## Review evidence and remaining gate

A fresh implementation review requested changes: missing checkout object refresh, failed removal retaining evidence, short-SHA test fixtures, and long-line candidate preview comparison. All four received source changes and regression test source. A second fresh-context whole-branch review returned **approve (static-only)**, with two minor findings (per-file cap visibility, stale timestamp wording); both were addressed with regression source and the rulings above.

Additional static inspection corrected required ReviewResult fixture members, profile-specific request fields, direct strict-template rendering fixtures, and filesystem-port wrapper implementations. `git diff --check` passes. These are inspection claims, not compilation/test claims.

## Authorized verification results

- `dotnet restore --locked-mode`: passed; package locks unchanged.
- First build exposed SDK `GitRepository.IsDisabled` being nullable; mapper now uses `== true`, with a null-value regression assertion.
- First full test run exposed an ordering fixture with no successful sync time and a verification-profile fixture returning non-JSON. Both fixtures corrected; production ordering/verifier behavior unchanged.
- Enabled-health integration initially used the shared process fake's no-match exit code; changed that test to explicitly return successful `--version` output.
- Added optional real-ripgrep smoke coverage for fixed argv, credential-path exclusions, qualified repository filtering and per-file saturation. Targeted integration passed (not skipped).
- `dotnet build --no-restore`: passed with zero warnings and zero errors; new xUnit cancellation warnings corrected without suppression.
- `dotnet test --no-build --no-restore -p:CollectCoverage=true`: full solution passed, including architecture checks and the enabled-health endpoint. All production assembly line gates passed: Core **95.62%**, Infrastructure **95.65%**, Service **97.66%**. The `-p:` spelling avoids Git Bash rewriting `/p:` as a path.
- `git diff --check`: passed.

Container image build could not run because Docker is not installed here. Live ADO organization sync, model-assisted review drafts, full-solution Linux execution and O13 rollout were not performed. Feature defaults remain disabled. Preserve the existing host-owned worktree for PR feedback.

## Linux CI follow-up

Linux CI reported a bUnit stale-handler race in `StartReviewPageTests.Normal_confirmation_cancel_then_accept_is_nonforce_and_freezes_choices`: the confirmation continuation can queue a render between a DOM lookup and event dispatch. The pending-event blocks in that test and the equivalent pending-draft test now run inside `page.InvokeAsync`, preserving all frozen-choice and single-submission assertions. No production behavior changed.

Verified using the already-cached Linux Alpine .NET 11 SDK image through Podman, with an isolated source snapshot (Windows build artifacts untouched): StartReviewPage tests passed, both pending-submission scenarios passed 20 repeated runs, and the complete Service suite passed in Release with **97.65%** line coverage. Ubuntu CI remains the authoritative check for that runner.

A final fresh-context post-verification review of the feature returned **approve**, with no findings. Sync cancellation checkpoint coverage also passed its targeted run and the subsequent full solution run.

Single-PR handoff targets `main`: this worktree's starting HEAD exactly matched both local main and origin/main, and origin/HEAD points to origin/main. No history rewrite or cleanup is planned.

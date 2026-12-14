# Plan 08 — Retire `/fixit` and review pushes; keep `/resolve`

| | |
|---|---|
| Branches | `cleanup/08a-retire-fixit` → `cleanup/08r-resolve-push-recovery` → `cleanup/08b-remove-commit-on-head` |
| Dependencies | 08a requires plans 06 and 07; 08r requires 08a; 08b requires 08r plus the legacy drain gate. Plan 04 is independent. |
| Commits | 08a `refactor(autofix)!: retire fixit and stop review pushes` · 08r `fix(resolve): recover ambiguous pushes from durable intent` · 08b `refactor(autofix)!: remove drained legacy push recovery` |
| Risk | high: command retirement, commit identity, durable recovery and a table drop |
| Size | 08a L, 08r L, 08b M; estimate reliability low until recovery/schema tasks are designed |

## Goal

There should be one system that edits code on an author's request: the resolve pipeline. The review pipeline goes
back to being read-only. It publishes findings and authorized deterministic homoglyph suggestion blocks
and never writes to the branch. `/fixit` is removed, not routed through resolve. `/resolve` remains
opt-in and keeps its creator/commenter authorization, watermark, command filtering, private checkout,
verification and claim/head-pin/fast-forward push guards.

This file keeps its existing filename so links into `plans/cleanup` remain valid. Applying this plan
never enables `Resolve:Enabled` or `Resolve:DiscoveryEnabled` by default.

## Before 08a: two systems doing the same job

| Concern | `/fixit` (review pipeline) | `/resolve` (resolve pipeline) |
|---|---|---|
| Command detection | `Domain/FixCommandDetector.cs` (102) | `Domain/ResolveCommandDetector.cs` |
| Edit pass | `AutoFixFindingsStage.RunCommandedPassAsync` (single file, single range) | `ApplyFixesStage` (multi-file per thread) |
| Commit + push | Claim/head pin → durable push intent → CAS push → confirm | Claim/head pin → CAS push → persist actions |
| Durable outcome | `PushedFixes` plus ancestry-based recovery for ambiguous pushes | `ResolveActions` is written after push; needs durable intent before deletion of the older recovery system |
| Loop guard | `LoopGuard` (82) via `AutoFix:CommitAuthorEmail` | n/a |
| Replies | `PublishFindingsStage` commanded section + reconciliation (≈ 150 of its 500 lines) | `ReplyCommentsStage` |

`CollectCommentsStage` already skips `/fixit`. Keep that exclusion, with a retirement comment: without
it, ordinary-comment collection with `RequireCommand=false` could reinterpret an old suggestion request
as permission to commit. `ResolveCommandDetector` must continue to recognize only `/resolve`.

## Confirmed decisions (supersede the original suggest/commit split)

- **Remove `/fixit` outright.** No alias to `/resolve`, suggestion-only resolve mode, retirement reply,
  or `SuggestOnly`/`SuggestedResolution` types. Ignore the retired command in automatic collection,
  even when command filtering is off. Release documentation explains that `/resolve` requests commits.
- **Drop review CommitOnHead.** Stop all new review push intents in 08a, including deterministic ones;
  retained recovery code exists only to finish old durable records. Homoglyph fixes remain authorized
  suggestions and perform no review-checkout writes.
- **Keep `/resolve` opt-in.** Its enable flags and immutable identity allowlists are not relaxed.
- **Move commit identity to Resolve.** Add `Resolve:CommitAuthorName` / `Resolve:CommitAuthorEmail`, validate
  them when resolve is enabled, and migrate `PushCredentials`, deployment config, fixtures and docs.
  Resolve currently reads these values from AutoFix; deleting those keys alone would break it.
- **Durability before deletion.** Resolve must persist push intent before the irreversible mutation
  and recover ambiguous outcomes without retrying pushes. A post-push `ResolveActions` write alone
  is insufficient. Run 08r before removing legacy recovery in 08b.

---

## 08a — Retire `/fixit` and stop all new review pushes

### 1. Remove the command path, not its retirement exclusion

- [x] Delete `FixCommandDetector`, `FixCommand`, `FixPromptBuilder` and their command-only templates,
      callers and tests after searching all references. Keep the small `/fixit` exclusion in
      `CollectCommentsStage` (case-insensitive, leading whitespace and command-word boundary rules).
      Apply the same retirement eligibility rule in discovery/gates and pending-thread processing:
      a retired-command-only change on an unchanged head must not schedule empty comment work or
      generate a reply through generic triage. Retain independently eligible new-head reviews and
      other comments; do not duplicate slightly different prefix parsers across these callers.
- [x] Remove `AutoFixFindingsStage.RunCommandedPassAsync`, commanded helpers/editor/agent dependencies,
      `AutoFixOutcome.FixCommands` / `FixCommandReplies`, commanded publication/reply handling and audit writers.
      Remove unused `GetCommandedFixThreadIdsAsync` port/store/fake implementations, but retain the
      historical command-key exclusion filters described below until the stored rows are gone.
- [x] Remove command-only `PostSuggestionThreadAsync` port/adapter/instrumentation/fake implementations
      and renderers if no surviving caller needs them. Deterministic suggestion blocks use the normal
      finding writer; retain their formatting and authorization.
- [x] Delete `AutoFix:EnableThreadFixCommands` / `FixPassMaxIterations`, their validation/config/docs
      and obsolete tests. Add no alias, per-command public denial or retirement-reply path.
- [x] Keep `ResolveCommandDetector` limited to `/resolve`. Add discovery, gate and collection regressions
      proving `/fixit` causes no edits, suggestion, reply, push or command-triggered resolve enqueue.
      Test both `RequireCommand` values, enabled ordinary-comment discovery, bot acknowledgements,
      mixed case, whitespace and the exact boundary (do not swallow unrelated `/fixitnow` text).
      Other independently eligible comments retain their configured resolve behaviour.

### 2. Stop legacy writes while preserving independent recovery

- [x] Remove CommitOnHead materialization, `CommitFixesStage`, its `StageId`/catalog/feature entry and
      review private-checkout selection. Reviews always use read-only pooled checkouts until plan 10b.
      Remove `AutoFixPublishMode`, commit granularity, `IsCommitOnHead` and their options/validation.
- [x] Remove `LoopGuard` and only its callers, metrics and builder members that become unused.
      Keep `ConventionalCommitBuilder` support used by resolve. A resolve push may be reviewed normally;
      review no longer pushes a follow-up commit, and resolve still obeys human-comment watermarks.
- [x] Remove new-run pushed-fix bookkeeping and commanded suggestion/reply blocks from
      `PublishFindingsStage`. Keep `PushedFixRecovery`, `PushedFixPublisher`, `PushedFixRecoveryService`,
      the `PushedFixes` table and required store/formatting members until 08b.
- [x] Run legacy recovery from pending stored records independently of `AutoFix:Enabled`, removed
      publication modes, current creator filters and new-review eligibility. Enumerate pending PR
      identities with a bounded store query; active discovery inventory alone misses closed/out-of-scope PRs.
      A failed/inaccessible recovery remains visible and blocks deletion, not silently discarded.
- [x] Assert that no review path can commit, push or create a new `PushedFixes` intent after deployment.
      Retained recovery may confirm remote evidence and finish replies only; it never retries a push.

### 3. Migrate the surviving commit identity

- [x] Add and validate `Resolve:CommitAuthorName` / `Resolve:CommitAuthorEmail` in `ResolveOptions`.
      Read them in `ServiceCollectionExtensions.Pipeline.cs` when building `PushCredentials`; remove
      the Resolve validation that currently requires AutoFix keys. With resolve disabled no identity
      requirement is introduced. Preserve redacted logging and environment-only credentials.
- [x] Move configured name/email values from `[AutoFix]` to `[Resolve]`; update compose/AppHost
      overrides, deployment instructions, `PipelineBuilderTestFactory`, option tests and actual commit
      identity assertions. Do not change the bot identity while changing its owning section.
- [x] Update README, AGENTS rules 6/8 and bot permissions: `/fixit` is retired, reviews make suggestions
      only, and resolve alone needs push permissions. No startup or PR reply claims `/fixit` moved to resolve.

### 08a done when

- [x] Retired commands are inert in all collection modes; `/resolve` authorization and commit behaviour
      remain intact. Review paths perform zero checkout writes and zero pushes.
- [x] Resolve uses its own validated identity, including a real-host option/DI regression.
- [x] New legacy intents are impossible, while pending recovery still runs with AutoFix disabled.
- [x] Delete command/CommitOnHead engine tests with their code; retain meaningful deterministic
      suggestion and legacy recovery tests. Coverage remains 95% without dead engines or filler.

## 08r — Give resolve durable push intent and recovery

This is a required, independently reviewable prerequisite, not a second output mode or a provider fallback.

- [x] Persist resolve-owned, run-scoped push intent BEFORE the external push: pinned head/branch,
      committed SHAs, affected threads and enough bounded reply data to reconstruct confirmed outcomes.
      `ResolveActions` currently upserts one row per PR/thread; do not overwrite an unresolved attempt
      when a newer command arrives. Add the minimum durable port/model/schema needed for immutable intent.
- [x] Keep claim/lease/head-pin/CAS checks immediately before push, including after intent persistence.
      Confirm the durable outcome before replies using a bounded audit token independent of request cancellation.
- [x] On a transport exception or crash, retain an unknown outcome. Reconcile via remote commit ancestry;
      never retry the push or rerun edits merely because confirmation/replies are missing. Unreachable
      commits can mean a later force-push, so they require an explicit operator disposition, not a
      fabricated rejection/success. Preserve captured action/reply provenance across restarts.
- [x] Ensure recovery is reachable when the latest command is already watermarked, the head is unchanged,
      or new-work gates would otherwise skip the run. Recovery does not execute the agent or create new commits.
- [x] Add forward schema migrations for deployed databases, shared fakes and architecture assertions.
      Port every relevant existing push-intent regression to the surviving resolve system before retiring it.

### 08r done when

- [x] Crash before push, remote-accepted push followed by transport failure, crash before confirmation,
      crash before reply, later force-push, repeated recovery and a newer command on the same thread
      are covered by deterministic tests. Confirmed recovery replies once and makes zero new pushes.
- [x] A lost claim/lease prevents the irreversible boundary; durable execution completion remains
      independent of recovery diagnostics. Unresolved outcomes are visible and never auto-reclassified.

---

## 08b — Finish retirement by removing drained legacy recovery

### Gate before starting

08a and 08r must be deployed and verified first. Stop every old writer and quiesce workers/submissions
before the final drain check and schema migration; a query while old binaries still write is not a gate.
Back up the database, export any required audit history, and enumerate pending records across ALL stored
PRs, including closed PRs and those outside current discovery filters.

```sql
SELECT COUNT(*) FROM PushedFixes WHERE ReplyPosted = 0 OR Pushed = 0;   -- must be 0
```

A discovery cycle alone does not guarantee zero: unconfirmed commits that are no longer reachable and
missing/inaccessible threads can remain forever. Recover reachable outcomes; for every other record,
obtain an explicit operator-approved, evidence-backed disposition and retain that audit before using
an approved abandonment/cleanup operation. Never mark a record pushed/replied merely to pass this query.
If any unresolved row remains, 08b is blocked. With a fresh empty database record that fact instead of
inventing a drain. Keep resolve-owned push intents/actions intact.

### Delete the legacy recovery surface

- [ ] `Core/AutoFix/PushedFixPublisher.cs`, `Core/AutoFix/PushedFixRecovery.cs`,
      `Service/Discovery/PushedFixRecoveryService.cs` and only their DI/discovery/dashboard wiring.
      Preserve the resolve-owned recovery from 08r and its independent reporting.
- [ ] Legacy `PushedFix` domain/entity types, `SqliteFindingStore.PushedFixes.cs`, DbSet and pending-PR
      enumeration added for the drain. Remove the corresponding `IFindingStore` members and fake state.
- [ ] Any old committed-fix formatting or `AppliedFix` metadata now used only by deleted recovery.
      Do not remove resolve's `AppliedResolution`, commit builder, identity or push-intent state.
- [ ] `RepoCheckoutPool.AcquirePrivateAsync` comments: private writable checkouts serve resolve;
      review acquisition remains pooled until the separate measured plan 10b.

### Keep, then check

- [ ] `AppliedFix.CommandKeyPrefix` (`"thread-"`) filters in `SqliteFindingStore` (≈ 65, 138, 236, 246–259),
      `FindingDecisionService` (≈ 30) and `PriorReviewContextBuilder` (≈ 32). They hide commanded-fix audit rows.
      No new commanded rows are written after 08a. Remove the filters only when
      `SELECT COUNT(*) FROM Findings WHERE DedupeKey LIKE 'thread-%'` returns 0. That may be immediately on a fresh database.

### Migration

```bash
SERVICE_ROOT="$(pwd)/src/ReviewForge.Service"
dotnet ef migrations add DropPushedFixes \
  --project src/ReviewForge.Infrastructure --startup-project src/ReviewForge.Service \
  --output-dir Persistence/Migrations -- --contentRoot "$SERVICE_ROOT" --environment Production
```

`PushedFixes` is an EF entity, so removing it from `FindingStoreDbContext` makes EF generate the `DropTable`.
Inspect the generated file, and make sure `has-pending-model-changes` is clean. Update the schema
inventory in `docs/database-migrations.md`; never drop the new resolve-owned intent records.

### Tests (08b)

- [ ] Retire `PushedFixRecoveryTests` / `PushedFixRecoveryServiceTests` only after their live recovery
      invariants are covered by 08r. Commanded/CommitOnHead/LoopGuard tests were retired in 08a.
- [ ] Keep real homoglyph service integration plus test-fixer pipeline cases and deterministic
      `AutoFixPublishTests`. Review writes stay suggestion-only and honor existing author/rule gates.
- [ ] Add fresh/populated upgrade tests: the legacy table disappears only after the drain, resolve
      intents/actions and `RunExecutions` survive, and repeated startup works.
- [ ] Update architecture stage/port assertions and historical-prefix filters only when safe.

### Docs (08b)

- [ ] Remove the remaining legacy-recovery/table references from README, AGENTS and dashboard docs.
      Keep migration history and command-retirement notes accurate rather than demanding zero mentions.
- [ ] State the surviving rule: deterministic fixes are authorized suggestion blocks; `/fixit` is
      ignored; `/resolve` alone edits/commits under the existing guards with durable resolve recovery.
- [ ] Check that the 08a identity/config migration and bot permission instructions remain complete.

## Verification

```bash
git grep -n "FixCommandDetector\|CommitFixesStage\|PushedFix\|LoopGuard\|CommitOnHead\|IsCommitOnHead\|EnableThreadFixCommands" -- src tests docs README.md AGENTS.md
# Review matches: forward/historical migrations, explicit absence tests and retirement notes may
# retain names. No live legacy implementation/registration/caller remains after 08b.
git grep -n "/fixit" -- src tests  # Only retirement exclusion and negative regressions, never an alias.
```

End-to-end on a sandbox PR:

Only with separate sandbox/provider-write authorization:

1. Comment `/fixit` on a finding thread → no edit, suggestion, retirement reply or command-triggered run.
2. Comment authorized `/resolve` → bounded changes are verified, committed and CAS-pushed; durable
   outcome precedes the reply. Repeat/recover → no second push.
3. Review the resolve-produced head → normal review, with no review-side branch writes or loop.

## Risks & rollback

- `/fixit` is inert regardless of resolve configuration. Explain the breaking command removal and
  commit-identity move in release/deployment notes; do not silently alias it to a committing command.
- Dropping `PushedFixes` loses its audit rows; export required history and back up first. A successful
  drain cannot be inferred merely from elapsed time or current active PR inventory.
- 08r adds a forward persistence migration. Keep unknown pushes recoverable during rollouts and stop
  old/new writers from overlapping. Production rollback uses a consistent backup and compatible
  binary per `docs/database-migrations.md`, not a destructive down migration.

## PR descriptions

> **08a. Breaking command/config change.** Removes `/fixit` and all new review-side commits/pushes.
> Resolve remains opt-in; its commit identity moves from AutoFix to Resolve. Legacy push recovery
> continues independently until its durable records are drained.

> **08r.** Adds pre-push durable resolve intent and ancestry-based recovery for ambiguous outcomes.
> Confirmed recovery completes replies without rerunning edits or retrying pushes. List actual
> crash/transport/claim-loss evidence; do not claim unperformed sandbox verification.

> **08b.** Removes only drained legacy review-push recovery and `PushedFixes`, after the documented
> quiescence/export/disposition gate. Resolve intent, actions and recovery remain intact.

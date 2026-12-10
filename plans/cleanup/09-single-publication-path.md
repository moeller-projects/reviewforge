# Plan 09 — Draft-first reviews and one safe publication path

| | |
|---|---|
| Branches | `cleanup/09b-shared-finding-writer` → required `cleanup/09c-draft-first` |
| Base | 09b requires 06 and 08b; 09c requires 09b. Upstream adapter replacement (04) is independent. |
| Commits | 09b `refactor: share audited finding publication` · 09c `feat(review)!: persist drafts and publish verified findings by default` |
| Risk | high: publication safety, verification, persistence/API migration, votes and summary behaviour |
| Size | 09b M, 09c L; estimate reliability low until migration and integration-test inventory is complete |

## Goal

Every review uses one investigation/capture pipeline and persists its findings before external
publication. One Core finding writer serves automatic and explicit human publication with the same
intent, ownership, head-pin and reconciliation rules. Publication policy controls what is posted;
it does not fabricate human approval or revive conversation recording.

The draft-first decision is confirmed. 09a below records the analysis, not an open choice between
09b-only and 09c. No runtime spike or successful provider/host verification is implied.

## Today

| | Pipeline (`PublishFindingsStage`, 500 lines) | Draft (`DraftFindingPublisher` 221 + `DraftReviewService` 346) |
|---|---|---|
| Trigger | stage in the review pipeline | dashboard / MCP `publish_review_findings` after human approval |
| Pre-write intent (`PublicationAttempted`) | **no** | yes (`SetFindingPublicationAttemptedAsync`) |
| Post-crash reconciliation | dedupe-key lookup on next run | `ReconcileSelectedAsync` against live threads |
| Head-SHA TOCTOU guard | yes (before writes and before replies) | yes (`head-changed`) |
| Comparison before write | `CompareFindingsStage` | `DraftReviewService.CompareAsync` |
| New-information update replies | yes | yes (`FindUpdateTarget` / `FormatUpdate`) |
| Existing live-thread deterministic-fix replies | yes | preserve applicable behaviour during extraction; current draft path differs |
| Summary comment + reviewer vote | yes | no |

Plan 08a removes commanded suggestions and new review-push bookkeeping; 08b removes the remaining
legacy recovery. Re-measure `PublishFindingsStage` after those changes rather than relying on old
line-count savings. Draft publication already supports finding updates: do not lose them in extraction.

The draft path is already the safer one: it records intent before the write. The pipeline path does not, so a
crash between `PostFindingThreadAsync` and `MarkFindingPublishedAsync` relies on dedupe-key rediscovery.

## 09a — Analysis and confirmed design boundaries

1. **Write primitive.** Extract the whole job: stored intent/original attempt identity → eligibility,
   claim/lease and head checks → exact anchor/marker/body preparation → inline/general post or owned
   thread reply → durable outcome. Clear intent only when the external write provably never started.
2. **Thread updates.** `DraftFindingPublisher` already calls `FindingPublication.FindUpdateTarget` and
   `FormatUpdate`. New-information and applicable fix replies belong with finding publication, not
   duplicated side paths. Triage/status writes remain separate guarded orchestration and may not
   smuggle withheld findings into public replies/reopened threads.
3. **Summary and vote.** After each confirmed publication batch, common orchestration calculates the
   vote from public findings and existing blockers. Manual publication uses it too. Optional summaries
   are a single timestamped snapshot per run, not editable comments or one comment per later batch.
4. **Claims.** Core accepts a live guard supplied by the caller. Worker guards include both the PR
   owner and the fenced, unexpired attempt lease from 06; explicit dashboard actions hold their own
   PR claim. Never import Service claims or SQLite/vendor SDKs into Core.
5. **Port boundary.** Put `FindingWriter` in `Core/Publication` behind `IPullRequestSource` and
   `IFindingStore`; keep selection/version/authentication DTOs in Service. Reuse existing
   `FindingPublication` provenance rather than inventing a second marker protocol.

Evidence: `Api/DraftFindingPublisher.cs`, `Pipeline/FindingPublication.cs`,
`Pipeline/Stages/PublishFindingsStage.cs`, `Pipelines/PipelineDefinition.cs` and
`Pipeline/Stages/VerifyFindingsStage.cs`. Capture at `e2948e0d`; refresh paths at implementation.

## 09b — Shared finding writer and durable reconciliation

### Design contract

`Core/Publication/FindingWriter.cs` owns finding thread creation and finding-related replies. Inject
ports and `ILogger<FindingWriter>`, not a Service dependency or a pass-through wrapper around a mapper.
Keep its input to the immutable publication attempt plus a live guard; choose exact DTOs after auditing
both callers. A stored row and a live `RichFinding` must resolve to the same final payload.

- Preserve distinct `Posted`, `AlreadyPosted`, duplicate/not-attempted, head/guard refusal, definite
  pre-write failure and **Unknown** outcomes. Never collapse an ambiguous remote result into Failed.
- Prepare the final fix-range anchor, inclusion settings and publication marker consistently with
  stored provenance. Carry the original run ID, head, finding payload and update-thread target into
  reconciliation: `FindingPublication.Marker` includes the run ID, so a newer run's marker is not a
  substitute for the original attempt.
- Store intent before the host call. After a host call starts, cancellation/transport/store exceptions
  leave intent conservative. Confirm successful writes with bounded audit IO independent of a browser
  disconnect. Clear pre-write intent only when no external write could have happened.
- Discover unresolved attempts across prior/failed runs through the store before authorizing a new
  conflicting publication. Reconcile with fresh, bot-owned thread evidence using the original attempt;
  pending visibility is not permission to repost. A bare dedupe key alone is not semantic coverage.
- This is dedupe-safe recovery, not an unconditional exactly-once host guarantee. Unknown outcomes
  remain visible and require reconciliation. Worker errors fail the run; Service actions retain their
  structured partial/unknown results rather than throwing away earlier confirmations.

### Steps

- [ ] Move `FindPublication` / `PersistPublicationAsync` / `SetPublicationIntentAsync` logic from
      `DraftFindingPublisher` into `FindingWriter`, including owned-thread updates and exact original
      attempt identity. Extend the store minimally to enumerate unresolved prior attempts if needed;
      include schema/fake changes when existing persisted payloads cannot reconstruct the attempt.
- [ ] `PublishFindingsStage`: delegate inline/general posts, updates and applicable fix replies to
      the shared writer. Preserve bounded concurrency and the bounded write-set cancellation policy,
      but keep live claim/lease checks and pinned-head rechecks before every external mutation.
      Continuing a write set under shutdown never bypasses a lost/expired lease.
- [ ] `DraftFindingPublisher.PublishRowsAsync` / `ReconcileSelectedAsync`: delegate to `FindingWriter`. The
      draft-specific parts (selection, decision eligibility, result DTOs) stay in the Service.
- [ ] Register `FindingWriter` once in DI (Pipeline extensions) and inject it into both.
- [ ] Pipeline publication records `PublicationAttempted` before each write. Recovery of a later run
      uses the prior attempt's stored provenance; do not reconcile only the current run's rows.
- [ ] Preserve the processed-comment snapshot: publication refreshes must not mark new human comments
      processed. Summary/vote orchestration stays outside the per-finding writer.

### Tests (09b)

- [ ] New `FindingWriterTests` (Core): inline/general post; owned update/fix reply; correct suggestion
      anchor; duplicate; head change; lost/expired lease; pre-write cancellation; definite pre-write
      failure with intent cleanup; remote acceptance followed by transport/store failure; pending host
      visibility remains Unknown; successful reconcile causes no duplicate or blind retry.
- [ ] Existing `PublishFindingsStage` tests (`FindingPublicationAuditTests`, `CompareFindingsStageTests`,
      `AutoFixPublishTests`, `CoverageGapTests`) and `DraftReviewServiceTests` / `FindingComparisonPublicationTests` /
      `SuggestedFixPublicationTests` must pass unchanged. Any change in their assertions needs a sentence in the PR.
- [ ] Add crash/restart tests for both the same reclaimed execution and a DIFFERENT new run ID.
      Reconcile the original accepted post/update and retain earlier confirmations after a later
      failure. Test original head/payload and bot ownership; a new marker or unowned thread cannot
      falsely confirm an older attempt.
- [ ] 09b done when both callers use one writer and all retained production-contract assertions pass
      at 95%. Intent/recovery behaviour changes are documented; 09c policy changes do not leak into
      this extraction layer.

## 09c — Required draft-first pipeline and publication policy

### Confirmed policy

Every review captures a draft; publication is a subsequent guarded step in the same execution for
automatic modes, or an explicit later human action for Manual. It is not a new fire-and-forget worker
or a second review engine. Automatic eligibility is not a fabricated `FindingDecision.Approved` event.

| `Review:PublishPolicy` | Automatic publication after normal validation/comparison |
|---|---|
| `Manual` | None. Enqueueing, capturing or approving a draft causes no PR writes. |
| `Verified` (**default**) | Model findings only when `Confirmed` AND likelihood `Expected` or `Plausible`; validated `Deterministic` findings also qualify without an extra model call. |
| `All` (explicit configuration) | Confirmed model findings regardless of likelihood, plus validated deterministic findings. It bypasses likelihood filtering, not the mandatory verifier or technical publication guards. |

`Theoretical` / `Unknown` likelihood does not qualify under Verified. Deliberately unchecked findings
remain drafts under EVERY automatic policy, including All. Rejected, invalid or failed findings never
become automatically eligible; severity does not override likelihood. Human publication retains the
existing technical eligibility checks and explicit acknowledgement for Unverified findings; it cannot
override denied paths, invalid anchors or rejected findings by recording an approval.

- **Verification always runs.** Remove `VerifyFindings:Enabled`, its configuration/DI branching,
  option validation and UI/MCP feature gates. No model call is needed when there are no model
  candidates; deterministic evidence remains its own verification status.
- **Caps produce partial results, not a failed whole draft.** Verify up to the configured finding
  budget and record the remainder as `Unverified` with a clear cap reason. Preserve them for human
  review and report coverage honestly. Do not equate intentionally skipped candidates with Rejected.
  Provider exceptions, malformed verifier responses and other actual stage failures still fail the
  run visibly; remove the normal-review silent fail-open path. An unexplained omitted verdict is not
  evidence of successful verification. No automatic publication follows a failed verification stage.
- **Manual publication updates votes.** After confirmed manual or automatic publication, use the
  same aggregate voting rules. Published attention-requiring issues, unanswered questions and unmet/
  uncertain acceptance criteria retain their existing blockers. Calculate against aggregate confirmed
  publication state and current open threads, not just the latest selected batch; an earlier open
  public issue must not be cleared by a later withheld-only batch. If only withheld drafts remain,
  leave `NoResponse`, even if `CleanRunVote` is configured to approve. Truly clean outcomes retain
  the existing clean-vote setting. A human approval alone changes neither publication nor vote.
- **Optional immutable summary.** Add `Review:PublishSummary` as a typed Boolean defaulting to **false**.
  It controls review summary creation, not finding posts, replies or votes. When enabled, post at
  most one timestamped snapshot per run after its first publication phase: the automatic phase for
  Verified/All, or the first explicit publish action for Manual. Manual capture alone posts nothing.
  Include bounded published/withheld counts and honest verification-coverage counts only—no withheld
  titles/details, unfiltered model narrative, dashboard links or new dashboard URL configuration.
  Later publication changes the vote but never edits/reposts that summary or updates its counts.
  Disabling the switch deletes no existing comment. Resolve summaries remain unchanged.
- **Summary recovery is durable too.** Persist a run-scoped summary identity and the frozen timestamp/
  counts/body before its host call; reuse that snapshot on recovery. Confirm/reconcile ambiguous
  outcomes before any retry, never regenerate later counts or claim exactly-once transport semantics.
  Reuse general-comment posting with a stable marker; no comment-edit port is needed.

### Implementation slices (one 09c PR, or smaller dependent PRs with these boundaries)

1. **Persist policy and migrate safely.** Add run/request policy metadata through domain, queue,
   store, options, status DTOs and shared fakes. Pin the selected policy when enqueueing so a restart
   or later config change does not convert queued Manual work into automatic publication. Use forward
   migrations for deployed schemas, including raw-SQL queue columns. Keep execution completion markers
   independent of payload/diagnostics and preserve all existing history and human decision versions.
2. **Unify investigation and persistence.** Merge `Pipelines.Review` / `.ReviewDraft` and their duplicated
   begin/persist implementations. Keep gate skips unpersisted, an early run shell after the gate,
   durable captured finding/verification payload BEFORE external writes, and terminal completion only
   after all required stages. Audit any remaining late termination so a gate-terminated run never
   leaves a persisted shell. Do not delete the capture boundary merely to reduce stage count. A failed
   automatic publication fails the run while retaining captured payloads, confirmed outcomes and
   unresolved intent for recovery; do not label a failed stage as a successful completed review.
3. **Apply mandatory verification and policy.** Migrate `VerifyFindingsStage` strict-draft/fail-open
   branches to the common contract above. Keep real tuning budgets. Keep raw candidates and reasons
   in observations; automatic filtering is publication eligibility, not loss of captured findings.
   Deterministic suggestion preparation remains authorized and read-only; AutoFix/Resolve enable flags
   are not removed. Finding-related updates/reopens/replies must not bypass policy using withheld data.
4. **Keep one guarded publication flow.** Select auto-eligible rows by persisted policy or explicitly
   selected/versioned human-approved rows, then call the same writer. Preserve fresh semantic comparison,
   technical eligibility, claim/lease/head pin, unknown-result exclusion and independent audit IO.
   Preserve existing owned-thread triage where authorized; Manual capture never mutates PR threads.
   Batch orchestration then updates the vote and conditionally posts/reconciles the frozen summary.
5. **Migrate all callers and UI.** Keep REST/MCP review and draft entry points. Normal REST,
   `enqueue_review` and discovery select configured policy **Verified by default**, NOT hard-coded All;
   explicit draft requests / `enqueue_review_draft` select Manual. Keep the dashboard's deliberate
   Manual default and explicit enqueue/publish confirmations. Remove verification-disabled capability
   errors, not authorization/rate limits. Update CLI/status consumers, stage plans, API docs and fixtures.
   Publication progress/unknown outcomes and partial verification must remain distinct from human
   approval and execution success. Do not show auto-published rows as pending-approval work.
6. **Preserve old identities and gate meaning.** Read/migrate historical `ReviewDraft` rows and queued
   requests as Manual; old ordinary records remain readable without retroactive publication. Remove
   the separate new-execution kind only after queue/history/status compatibility is tested. Audit raw
   SQL `Pipeline='Review'` filters, head-review gates, carry-forward/dedupe, last-observed-comment
   watermarks and dashboard history. A completed Manual capture must not accidentally mark a head
   reviewed or suppress a requested normal review of that same head.
7. **Docs/config/release migration.** Add `Review:PublishPolicy = "Verified"` and
   `Review:PublishSummary = false` to shipped config; remove `VerifyFindings:Enabled` and document
   mandatory verifier cost/latency. Keep the rest of `[VerifyFindings]` as budgets. Update README,
   AGENTS, dashboard docs, REST/MCP schemas and deployment overrides. State default-publication, vote,
   partial-verification and summary changes explicitly; this is not behaviour-preserving extraction.

### 09c tests and done conditions

- [ ] Core truth-table tests: Manual/Verified/All × Confirmed/Deterministic/Unverified/Rejected/Failed,
      likelihood Expected/Plausible/Theoretical/Unknown, validation rejection and duplicate status.
      High severity never bypasses the selected rule; deterministic fix allowlists remain independent.
- [ ] Over-cap regression: candidates above budget survive as Unverified drafts, eligible checked
      findings can publish, and no automatic policy posts unchecked rows. Missing/malformed/provider
      failure cases fail visibly, preserve available capture and make no later automatic PR writes.
- [ ] Real-host REST/MCP/discovery tests: new normal requests default Verified; explicit All is opt-in;
      drafts are Manual without a disabled-verification gate; enqueue/approve/refresh never publish.
      Existing queued Manual requests remain Manual across restart/config/schema changes.
- [ ] Migrate factory toggles such as `WithFindingVerification`, options cases, MCP capability tests,
      `PipelineDefinitionTests`, worker/capture/history/architecture tests and dashboard JS/components.
      Do not merely delete failed assertions or keep a shadow draft pipeline to hold coverage.
- [ ] Manual publication through the shared writer preserves ID/version/head guards and unverified
      acknowledgement, posts only approved selections, and updates the vote after confirmed writes.
      Withheld-only outcomes leave NoResponse; existing public blockers still require attention.
- [ ] Summary absent/default/false: zero review-summary posts, with findings/replies/votes unchanged.
      Enabled: exactly one frozen timestamped snapshot can be confirmed per run; counts and pending
      coverage are honest, hidden sentinel details never appear, and later batches do not edit/repost.
      Test crash before/after remote acceptance and recovery using the original frozen snapshot.
- [ ] Manual capture performs zero PR mutations even when summaries are enabled. Human approval is
      independent of auto-publication provenance; Posted badges are not invented human approvals.
- [ ] Manual-then-normal same-head review, prior/failed attempt reconciliation, retained history,
      gate skips, terminal completion and old queued kinds remain correct after forward migration.
- [ ] All production coverage gates stay at 95%; new wire/default/API assertions replace only behaviour
      intentionally changed by this confirmed contract.

## Verification

```bash
git grep -n "PostFindingThreadAsync\|PostGeneralCommentAsync\|ReplyToThreadAsync" -- src/ReviewForge.Core src/ReviewForge.Service
# Finding creation/updates/fix replies go through FindingWriter; explicitly classify summary,
# existing thread-triage and resolve replies separately. A broad zero-match assertion is wrong.
git grep -n "VerifyFindings:Enabled\|VerifyFindings__Enabled\|IncludeVerifyFindings\|WithFindingVerification" -- src tests docs README.md AGENTS.md
# After 09c: no live enable switch or disabled-verifier mode; retirement/migration tests may name it.
```

Sandbox PR checks:

Run only with separate sandbox/provider-write authorization:

1. Normal review, default config → only qualified Verified findings, vote based on confirmed public
   issues/blockers, no summary. Withheld findings stay available in the dashboard.
2. Manual review → capture/approval makes no PR writes; explicit publication posts only approved
   findings and updates the vote. Repeat publication → AlreadyPosted, no duplicate.
3. Enable summaries → one timestamped counts-only snapshot. Publish another approved finding later
   → vote updated, original summary unchanged. No dashboard link or hidden finding narrative.
4. Interrupt a publish after remote acceptance → same/different-run recovery reconciles the original
   attempt and does not blindly create another finding or summary.

## Acceptance criteria

- [ ] There is one investigation pipeline and one finding-writer path for automatic/human publication.
- [ ] The policy/default/verification/vote/summary contract above passes its unit and host matrix.
- [ ] Original-attempt intent and summary-snapshot recovery are covered; unknown outcomes do not retry.
- [ ] Upgrade tests preserve queued Manual work, old history and independent completion markers.
- [ ] Authorized sandbox checks record actual evidence; an unperformed check remains a named gap.

## PR descriptions

> **09b.** Shares audited finding posts and owned-thread updates between automatic and human callers.
> Pipeline writes gain durable intent; uncertain outcomes reconcile using original run/head/payload
> provenance. No unsupported exactly-once guarantee or blind retry.

> **09c. Breaking defaults/config.** Every review captures a draft. Normal REST/MCP/discovery defaults
> to Verified (confirmed expected/plausible model findings plus validated deterministic findings);
> Manual remains explicit and All bypasses likelihood only. Verification is mandatory; caps retain
> unchecked drafts. Withheld-only votes are neutral, manual publication updates votes, and optional
> immutable counts-only summaries default off. Preserve queued Manual requests and prior history.

## Remaining execution gates

These decisions are confirmed; implementation and verification are not complete. Obtain authorization
before restores/builds/tests/provider or sandbox writes. Record migration/compatibility evidence and
refresh the caller inventory against the implementation base. No dashboard URL option, comment-edit
API, conversation store, secondary pipeline or automatic unverified-publication escape hatch is in scope.

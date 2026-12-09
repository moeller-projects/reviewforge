# PR09 publication design spike

Status: **independent design review and explicit user approval received; implementation starting in reviewed slices**.
Audience: implementer, independent reviewer and approving user. Purpose: settle PR09's three questions before code.
Structure: decisions and rationale [explanation]; evidence and policy tables [reference]; implementation slices [how-to].
The user explicitly approved this independently reviewed proposal. Behavior marked **Proposed** is the approved implementation target, not a claim that it already exists.

## 1. Decision summary and boundary

**Confirmed target:** persist draft data for every non-skipped review. Normal requests automatically approve only technically eligible Confirmed/Deterministic findings as `policy:auto`, then use the same publisher as REST/MCP. Unverified requires human approval, including disabled verification. Rejected/Failed/missing evidence fail closed. Normal disabled-verification requests still complete. Triage, summary and vote belong to the pipeline.

**Recommended design:** one Core finding publisher; one decision eligibility function; existing versioned decision history and publication attempt/receipt ledger. Extend existing source publication evidence to reviews without fixes; do not make a fake fix checkpoint with an empty candidate set. Publish synchronously inside normal review, before summary, target binding and continuation.

**Non-goals:** no new provider, fallback engine, dependencies, configuration, SSO/roles, generic journal framework, transcript/prompt storage, background publication queue, deferred automatic edits, ordinary `/resolve` change or PushedFixes retirement. Explicit draft requests remain read-only until explicit publication, and never acquire an automatic fix continuation.

Source of scope/approval gate: `docs/cleanup-plan.md:913–954`; completed prerequisite and remaining boundaries: `docs/cleanup-progress.md:334–360`. This document does not approve PR09, PR10 or PR11.

## 2. Current evidence map (observed, not proposed)

Paths below are repository-relative. `C/` = `src/ReviewForge.Core/`, `S/` = `src/ReviewForge.Service/`, `I/` = `src/ReviewForge.Infrastructure/`, `TC/TS/TI` = corresponding `tests/ReviewForge.*.Tests/` directories.

| Evidence | Observed contract |
| --- | --- |
| `S/Pipelines/PipelineDefinition.cs:53–112` | Normal graph optionally runs verifier, selects fixes, begins shell, triages, publishes summary/vote, binds, persists, continues. Explicit draft has earlier shell, strict verifier, comparison and persistence only; requires verification enabled. |
| `C/Pipeline/Stages/BeginRunStage.cs:21–43`; `BeginDraftRunStage.cs:14–38`; `PersistRunStage.cs:27–83`; `PersistDraftRunStage.cs:24–54` | Normal shell has accepted/carry-forward identities; explicit draft persists current accepted payloads only. Normal final persistence writes watermark/original start/observations and then SourceReviewPersisted. |
| `C/Pipeline/Stages/VerifyFindingsStage.cs:36–99,140–207`; `C/Domain/FindingObservation.cs:5–45` | A `homoglyph/` rule prefix currently initializes Deterministic/`homoglyph-analyzer` and bypasses verification. These inferred labels are **not trusted producer evidence**. Other candidates initialize Unverified; ordinary verifier errors become Failed, explicit drafts throw, and direct disabled-stage invocation records `disabled`. |
| `C/Pipeline/Stages/ExecuteReasoningStage.cs:55–87`; `C/Reasoning/ReviewTools.cs:60–145`; `ReviewCollector.cs:22–32,177–185`; `Reasoning/Rules/security.json:77–100` | Analyzer and model ingestion share collector/observation creation. Model-facing RecordFinding accepts homoglyph rule IDs exposed in the rule pack, so prefix/provenance strings alone cannot prove analyzer origin. |
| `S/Pipelines/PipelineDefinition.cs:66–82`; `C/Pipeline/ReviewContext.cs:98–139` | Important distinction: configured normal graph **omits** verifier when disabled; observations can remain Unverified/`not-run`, not `disabled`. PR09 must explicitly execute the disabled annotation path without calling a model. |
| `S/Dashboard/FindingDecisionService.cs:10–33,38–83` | Technical eligibility currently permits accepted Unverified and legacy missing observations. Decisions use run-local observation IDs (legacy dedupe IDs otherwise), expected version and head under PR claim. Single-decision path accepts an arbitrary nonempty actor passed internally. |
| `C/Domain/FindingDecision.cs:12–60`; `I/Persistence/SqliteFindingStore.Decisions.cs:20–81` | Immutable versioned events store actor but **no typed decision origin**. SQLite serializes head/version validation and append. Actor alone cannot establish provenance. |
| `S/Api/Endpoints.cs:183–210`; `S/Dashboard/FindingDecisionService.Batch.cs:18–58` | Authenticated endpoint derives `dashboard-session` or `header-key`, not request JSON. Batch internally allowlists these actor labels. Shared key is not a named human. |
| `S/Api/DraftReviewService.cs:70–91,159–217,233–292,309–330` | Query/publication restricted to successful completed ReviewDraft. Selected API requires Approved/version/head; legacy/MCP publish-all skips Unverified absent Approved/head. Neither verifies decision origin. Read-only reconciliation permits old-head evidence. |
| `S/Api/ReviewForgeMcpTools.cs:103–126` | MCP delegates legacy publish selection/all, has no approval tool. Publication is not itself human approval. |
| `C/Pipeline/Stages/SelectReviewFixesStage.cs:18–131`; `BindReviewFixTargetsStage.cs:11–51` | Before writes, selector freezes full eligible candidates, actual applied budget, literal source payload and targets. Selector presently has no verification/approval gate. Deterministic target binding requires a confirmed source receipt. |
| `C/Domain/FixContinuation.cs:25–60,143–189`; `C/Pipeline/Stages/SourceReviewDelivery.cs:11–120` | Source root/update target intents and exact reply/status fingerprints exist; deliveries live in first fix progress. Terminal preparation is not delivery. SourceReviewPersisted plus terminal items alone is insufficient for completion. |
| `C/Pipeline/Stages/ResumeReviewSourceStage.cs:17–98`; `S/Reviews/ReviewWorker.cs:74–118,150–187,270–329` | Pending checkpoint precedes execution-marker shortcuts; source resurrection uses frozen inputs, not reasoning replay. Supersession reconciles attempted effects. Original worker claim/queue lease protects continuation and acknowledgement. |
| `I/Persistence/SqliteFindingStore.cs:112–126,450–532` | Prior completed review lookup filters Pipeline=Review; pruning protects unfinished checkpoints/canonical work. Renaming every request to ReviewDraft would break prior-review/watermark behavior. |

### Question 1: can owned-thread updates use the draft publisher?

**Yes, after parity work; the current branch is not sufficient.**

| Dimension | Draft publisher today | Normal frozen source path today / required shared contract |
| --- | --- | --- |
| Operation selection | `S/Api/DraftFindingPublisher.cs:109–165`: fresh semantic comparison, owned open same-key target; reselects after saving attempt. | `C/Pipeline/Stages/PublishFindingsStage.cs:90–110,290–320,528–587`: frozen ROOT versus UPDATE dispatch; cannot turn a missing/closed UPDATE into ROOT. |
| Exact target | `C/Pipeline/FindingPublication.cs:33–39`: first matching active/pending current-bot-root thread; no frozen original ID/body/anchor. Reselection could choose another same-key owned thread. | `C/Domain/FixContinuation.cs:25–34`: UPDATE binds original ID, original root body, original anchor and key/current bot; new edit range remains separate. Revalidate before **and after** intent await; fail, never substitute target. |
| Reconciliation | Draft uses run/head/payload marker in any current-bot comment on same-key thread (`FindingPublication.cs:10–30`; publisher `196–204`). Existing old root alone is not proof of an UPDATE. | Frozen source requires exact literal ROOT body+anchor, or exact UPDATE body on original target with original owner/root/anchor proof (`PublishFindingsStage.cs:528–587`; `ResumeReviewSourceStage.cs:63–76`). Marker presence alone can match wrong body/range/operation. |
| Ambiguous call | Draft persists attempted before call; external-start exception becomes Unknown; retry without evidence never reposts (`DraftFindingPublisher.cs:127–134,151–190`). | Preserve that discipline, but durably freeze operation/body/target before attempt. Accepted/disconnected UPDATE remains pending until positive exact current-bot evidence, including beneath later human comments; changed head does not erase it. |
| Head/claim | Draft checks head at entry and final prewrite, claim after awaits (`:79–98,141–165`). Explicit reconcile intentionally reads old-head evidence (`:17–44`). | Same checks plus original worker lease guard; final head read after final target/intent awaits, immediate claim/lease guard before write. Recovery may confirm old-head evidence, never create stale output. |
| Presentation/history | Draft comparison persists metadata; requested IncludeSuggestedFix affects outgoing copy (`:96–99,148–150`). Reconciliation recomputes marker from stored payload. | Freeze actual rendered body/anchor/formatting policy, not a future formatter recomputation. Draft computes the marker before stripping Suggestion; its copied finding retains that marker, so marker recovery can work, but does not prove which rendered body/display policy was sent. Existing target is updated, not replaced with a root or a replacement review history. |

Further gap: pre-comparison attempted rows use key-only reconciliation (`DraftFindingPublisher.cs:202–204`) without current-bot/body/anchor proof. Keep only a clearly isolated historical compatibility reader; never write new intents with it or claim it meets new parity. Existing normal **non-checkpoint** branches are also weaker than frozen source behavior; extraction must strengthen new normal writes, not copy the weakest branch.

Existing evidence: `TS/FindingComparisonPublicationTests.cs:207–282` (`Same_key_obeys_semantic_verdict…`, `Ambiguous_update_requires_the_actual_bot_comment…`, legacy reconciliation); `TS/DraftReviewServiceTests.cs:342–396,495–536` (partial failure, independent audit, hidden accepted writes); `TC/ReviewFixRoutingTests.cs:106–156,207–235,286–317,559–572` (frozen UPDATE, supersession, exact evidence). These do **not** prove draft original-target/body/anchor parity or the proposed matrix.

## 3. Proposed approval policy (question 2)

Require trusted **candidate origin at ingestion**, technical verification evidence and trusted **decision origin**. Neither an approval nor a registered fixer repairs technical rejection or missing metadata. `FixOrigin.Deterministic` describes how edits are produced, not verification status; a model-origin finding with a registered fixer is not thereby Deterministic verification.

### Trusted candidate provenance (proposed prerequisite)

Persist a narrow server-owned `CandidateOrigin` (Unknown, Model, Analyzer) on each run-local observation, plus the server-selected analyzer identity for Analyzer candidates. Stamp it at distinct analyzer and model ingestion entrypoints: ExecuteReasoningStage's actual analyzer calls create Analyzer observations; ReviewTools.RecordFinding always creates Model observations. Tool arguments, RichFinding rule IDs, model JSON, confidence, fixer registration and free-form provenance strings cannot set or upgrade this origin. There is no model-facing origin parameter.

Carry this immutable origin with the observation ID through normal, regression and suppressed-candidate collection, validation/reanchoring, verifier snapshots, draft persistence, source envelopes and query DTOs. Verification reads the matching current-run observation, not a rule-prefix heuristic: only a recognized server analyzer can initialize Deterministic and bypass the model verifier. A Model candidate using a homoglyph rule follows ordinary model verification; disabled verification leaves it Unverified/disabled. A genuine server-verifier Confirmed result may make that Model candidate eligible normally. Same-key dedupe/carry-forward cannot borrow another candidate's or older run's Analyzer origin. Publisher/decision eligibility validates the coherent candidate-origin/verification/result binding again.

Legacy absent origin defaults to Unknown. **Never backfill trusted Analyzer or Model from rule ID, `deterministic-rule`, `homoglyph-analyzer`, registered fixer or existing status alone.** Preserve historical labels for audit, but they are insufficient authorization for new publication, even after Human approval; require fresh ingestion/verification. Read-only reconciliation of existing attempted writes still uses their frozen host evidence and must not discard the old obligation. No second provenance service or candidate framework is needed.

Acceptance must include a model RecordFinding for an exposed homoglyph rule, with analyzer-looking metadata and a registered fixer: it cannot become Deterministic, bypass verification or get policy approval from those labels. Test disabled verification (Unverified, Human-only), enabled genuine confirmation, actual analyzer ingestion (Deterministic), suppressed/regressed/same-key candidates and populated legacy migration (Unknown). Existing strings are not a migration proof.

### Complete eligibility matrix

All rows additionally require current-run accepted validation, valid accepted payload, matching observation/key/head, and no contradictory/unknown provenance. “Human” below means an explicit decision at the existing authenticated approval boundary, not a claim about a named person's identity.

| Verification evidence / finding origin | Normal policy decision | Trusted HUMAN Approved | Trusted POLICY Approved | Eligible publication |
| --- | --- | --- | --- | --- |
| Confirmed, trusted typed candidate origin + bound server-verifier result | Append Approved as `policy:auto` if no existing decision | Allowed | Allowed | Yes, after all other gates |
| Deterministic, typed Analyzer + recognized server analyzer identity | Same | Allowed | Allowed | Yes, after all other gates |
| Unverified, model origin: disabled/not-run/cap/missing verdict/insufficient context/trivial | **No automatic event** | Allowed | **Denied**, even with actor `policy:auto` or forged human-looking actor | Human only |
| Unverified, typed Model with analyzer-like rule ID or registered fixer | **No automatic event**; origin does not upgrade status | Allowed if coherent captured evidence | Denied | Human only |
| Confirmed/Deterministic with absent, unknown or contradictory verifier/analyzer provenance | No event | Denied | Denied | No; new review/evidence required |
| Rejected or Failed, any origin/reason | No event | Denied | Denied | No |
| Missing observation, missing verification/provenance, invalid enum, absent payload, unmatched mapping, validation NotRun/Rejected | No event | Denied | Denied | No; includes legacy metadata absence |

This partitions all verification statuses and metadata presence; request kind does not alter eligibility. Explicit drafts never generate policy approvals. Verification disabled leaves trusted analyzer findings Deterministic and annotates model findings Unverified/disabled; no submission rejection for normal Review. Preserve explicit draft verification requirement/strict error behavior; do not accidentally apply it to normal requests merely because they now store draft data.

Decision-state overlay (both origins): absent decision = pending, not Rejected; Pending/Deferred/Rejected blocks publication. Automatic policy only creates the first Approved event for an eligible normal finding with no prior decision; it never overwrites a human rejection/deferral or retries an ambiguous append blindly. Explicit Rejected is a user decision with required reason, distinct from verifier Rejected and from policy inaction. Human approval cannot override any technical-ineligible row. Latest event/version governs unstarted writes; already-attempted output must reconcile even after a later rejection, not be erased.

### Provenance and head binding

**Proposed:** add persisted `DecisionOrigin` (Unknown, Human, Policy) to existing FindingDecisions; server-owned constructors/writers supply it. Preserve actor as safe audit label. Human writer accepts only server-derived `header-key`/`dashboard-session`; reject reserved `policy:*`, unknown actor labels and client-supplied origin/actor. Policy writer is internal, writes Origin=Policy and literal `policy:auto`, and rechecks eligibility under the held PR claim. Store validation rejects origin/actor mismatches; publisher validates both plus evidence, not the actor string alone. Apply to single and batch decisions, SQLite/fake, DTOs and history.

Compatibility: prior schema has only server-derived human approvals at supported endpoints, no policy writer. Backfill known historical `header-key`/`dashboard-session` events as Human under that documented assumption; all others Unknown, never infer Policy from text. Test populated upgrade. This decision-origin backfill does **not** establish candidate origin: unproven legacy candidates remain Unknown/ineligible and require fresh evidence. A compromised shared key or database is outside this trust model: a key-authorized program can explicitly approve through the human boundary today. PR09 prevents internal automation masquerading as human; it cannot prove physical human involvement without new auth, which is out of scope.

Bind every decision to run ID + finding ID + immutable reviewed head + expected version. Compare request head to stored head under claim; before new external writes compare live host head too. A saved approval for H1 never authorizes H2 or a new run's observation. REST selected request keeps explicit head/version; add optional reviewed-head binding to legacy/MCP publication (omission binds to stored immutable head, never latest host head), preserving existing clients. Publish is not approve; MCP cannot synthesize Human approval merely by calling publish. Reconcile old-head attempted work read-only without demanding a new approval.

## 4. Proposed module, storage and ordering

**Purpose:** publish an explicitly authorized set of persisted findings exactly against their pinned operation, returning receipts or visible uncertainty.

Core `FindingPublisher.PublishAsync(runId, headSha, selections[id, decisionVersion], guard, ct)` and `ReconcileAsync(runId, ids, guard, ct)` own comparison-before-new-write, eligibility reread, frozen intent, attempt, host dispatch and atomic receipt attribution. Return per-finding Posted/AlreadyPosted/SuppressedDuplicate/Unknown/Failed/NotAttempted; distinguish new ROOT allocation from UPDATE receipt. Existing `IFindingStore`, `IFindingDecisionStore`, `IPullRequestSource` remain dependencies. Move selected result records out of Service into Core. No new port solely to wrap a single implementation: pipeline and Service adapters can inject the same Core module using existing ports. The supplied host guard covers claim+queue lease in worker, claim in API; Core never depends on InFlightClaims or SDKs.

Service retains auth, request validation, claim acquisition/release, status/error mapping and comparison/query DTOs. Core publisher never reacquires the pipeline's claim. Move comparison execution to the existing Core FindingComparer, not a second comparison engine. Pipeline retains triage, summary/vote and PR08 fix orchestration. Extend draft query/decision/comparison/publication boundaries to successful completed Review **and** ReviewDraft (never Resolve); only the owning active pipeline may publish DraftReady data before execution completion. External requests retain completed-run checks and cannot race the original worker claim.

**Necessary durable change:** source publication state cannot remain exclusively on `Progress[0]` of a nonempty fix checkpoint. Add one versioned run-owned operational publication envelope through narrow IFindingStore read/create/expected-revision-advance operations. Reuse/extract existing `FixSourceReview`, `FixSourceTargetIntent`, `FixSourceWrite`/delivery and summary attempt/receipt shapes/validators; extend the existing attempt/receipt ledger, not a parallel publisher journal. Envelope owns immutable review snapshot and monotonic source delivery progress for all normal reviews, including zero fixes. Fix checkpoint references this source run/envelope; new-format source progress has **one authority**, not duplicated mutable copies. Persist no model messages, prompts, credentials or arbitrary context.

Keep request `RunKind.Review`/`ReviewDraft`/`Resolve` unchanged. DraftReady/publication state is separate from execution kind and CompletedAt. Normal prior-review identity/carry-forward/watermark semantics remain Review; explicit draft never seeds the normal gate. Accepted current payloads and rejected/failed observations must be durable before policy decisions or host writes. Carry-forward identities remain identity history, not new auto-approval candidates.

```text
fetch -> gate (skip: no run/envelope/marker) -> unified BeginRun shell
 -> prepare/classify/enrich/reason/validate -> verify (including disabled annotation)
 -> compare -> unified PersistRun draft data (immutable head/payload/start/observations)
 explicit ReviewDraft: finalize read-only run -> marker/ack; no auto decision/triage/edit
 normal Review:
 -> internal policy approvals -> SelectReviewFixes (eligible authorized subset only)
 -> freeze full source intents + full finite fix candidates + actual applied budget
 -> pipeline triage + conservative vote -> shared publisher (await receipts)
 -> bind selected deterministic targets -> pipeline summary + final vote
 -> finalize source delivery/store completion -> same-claim private fix continuation
 -> source/plain/fix obligations fulfilled -> independent execution marker -> queue ack
```

Consolidate Begin pairs into one post-gate shell stage. Consolidate Persist pairs into one draft-data persistence stage before host writes; use a narrow source-completion update after output (not a second full payload rebuild). It sets source run Success/CompletedAt and checkpoint SourceReviewPersisted, preserving normal source-before-continuation behavior. Explicit draft finalizes at its read-only end. Resolve retains its existing completion semantics through the shared persistence implementation; no draft-policy execution for Resolve.

DraftReady is **not** SourceReviewPersisted. Preserve the latter's meaning for legacy records: source publication/persistence reached its boundary, not merely “data exists”. Resume never restores the old frozen in-flight Run over a newer DraftReady/completed row: merge only immutable-identical snapshot and monotonic receipts. Pending SourceReviewDelivery always resumes before a SourceReviewPersisted shortcut. Source payload/start/observations survive continuation failure unchanged. New completion predicate requires envelope deliveries + selected fix/plain obligations; no-opinion human pending findings are not outstanding external writes.

### PR08 integration when some findings wait for a human

- Before immutable fix selection, intersect automatic proposals with eligible **currently approved** findings. No Unverified/Failed/missing-evidence finding enters automatic selection merely because a fixer exists. Keep all finite eligible candidates, deterministic-first, applied budget 1–50; no candidate prefix cap.
- Pending human findings remain in draft data and summary counts, but have no allocated source target and no deterministic item requiring one. Thus BindReviewFixTargets has no missing-receipt deadend for them. If fresh publisher comparison suppresses a selected deterministic item before any attempt, record Selected→Skipped with the duplicate reason and bypass its target binding/edit; no fabricated receipt. A changed UPDATE target fails the source operation, never binds another same-key thread. Started uncertainty stays recovery-only.
- Later HUMAN approval and REST/MCP publication is **plain finding publication only**. It does not resurrect completed execution, create an auto-edit job or reuse a stale proposal/private checkout. A subsequent normal review may select newly eligible work under fresh gates. Explicit draft remains no-surprise-edit even after publication.
- Exact creator `/fixit` remains a separate explicit edit authorization on its existing anchored thread, not a finding approval or PR-wide `/resolve`. Its command-origin items can run independently without publishing an Unverified source finding. It never grants `policy:auto` or changes that finding's verification. Preserve exact thread/timestamp, creator/rules, authorized manifest and ordinary resolve separation.
- Freeze every selected command or its durable plain decline/budget obligation before writes. Do not advance watermark past an unselected/deferred command (retain current minimum-unselected timestamp-minus-tick behavior). No pending finding is itself a command; do not invent one. If a command cannot safely run, deliver its truthful bounded outcome; do not silently consume it.
- Keep CommitPreparing=9/BudgetDeferred=10, receipts/private byte checks, Suggestion rollback, pinned CAS/all-commit positive ancestry, accepted-only spending and plain output delivery. AutoFix still works with Resolve disabled and never runs Resolve.VerifyCommand. PushedFixes remains active canonical storage/recovery for new writes.

## 5. Proposed summary/vote policy (question 3; user approval required)

**Current dependency is not just posted findings.** `C/Pipeline/Stages/PublishFindingsStage.cs:432–469` posts summary after finding writes, counts published fixes, but computes needsAttention from **all accepted findings**, acceptance-criteria coverage/status, unanswered threads and uncertainties, independent of successful post count or human decisions. `C/Pipeline/CommentFormatter.cs:46–91` and `C/Templates/Comments/review-summary.scriban:5–33` count result.Findings (which can differ from accepted/post counts). Frozen PR08 summary is rendered before continuation (`SelectReviewFixesStage.cs:102–112`), so cannot honestly report later fixes as already applied. `CleanRunVote=None` currently leaves prior vote untouched, even if stale (`S/Pipelines/PipelineDefinition.cs:143–150`).

**Recommendation:** synchronous pipeline publication results; conservative attention policy. Pending approval is not clean, and suppressed duplicates are not proof that the author has no outstanding issue. Do not silently change configured CleanRunVote.

| Situation at source-output boundary | Summary / visible state | Vote and summary status |
| --- | --- | --- |
| Mixed published Confirmed/Deterministic and pending Unverified | Separate published roots, updates, already observed, duplicate suppressed and pending-human counts; say verification disabled/incomplete where applicable | WaitingForAuthor; summary active |
| All eligible findings pending/deferred or human-rejected | No invented posted findings; distinguish rejected decision from pending. Human rejection does not establish a clean technical rerun | WaitingForAuthor; active until subsequent normal review establishes clean |
| Failed verification or missing metadata | Excluded from publication; count separately as failed/evidence unavailable, not pending-human or zero findings | WaitingForAuthor; active; normal verifier fail-open run may complete with explicit incomplete verification, strict draft errors still fail |
| Verifier Rejected only, no remaining issues/questions/criteria gaps | Show rejected-candidate count, not actionable finding count | Configured clean vote; close summary |
| Any unmet/unknown criteria, criteria-bearing work item with no reported verdict, unanswered thread or uncertainty | Explicit incomplete coverage/question state even if nothing published | WaitingForAuthor; active |
| Truly clean: no actionable/pending/deferred/human-rejected accepted findings, failed/missing evidence, questions or criteria gaps | Clean source snapshot; no fix-success claim before continuation | Close summary; configured NoResponse/Approved/ApprovedWithSuggestions; None leaves prior vote untouched |
| Unknown host outcome or source-output failure | Durable Unknown, execution not successful/acknowledged; reconcile, never represent as clean or automatically repost | Conservative vote already set; no successful final summary until publisher settles |

Disabled verification alone is not a blocker when there are no model candidates; any resulting Unverified candidate is pending-human and blocks clean status. Before finding writes, pipeline sets WaitingForAuthor when any blocker above exists (also failed/incomplete verification); for a potentially clean run with a configured clean vote, first reset to NoResponse so a failed clean-summary write cannot leave a stale prior approval. After synchronous results and summary receipt, apply final vote. With CleanRunVote=None on truly clean work, preserve no-write semantics and explicitly show that prior vote was not reset; stale WaitingForAuthor may remain by operator choice. Every vote/status mutation rechecks head after final awaited intent/target reads and immediate claim/lease ownership. A vote failure fails the stage visibly; never swallow it.

Summary is a frozen **as-of source publication** snapshot, with reviewed head and run link. Count current-run observations separately: technically accepted by verification status, human decision pending/deferred/rejected, publication ROOT/UPDATE/already-observed/suppressed/unknown. Carried-forward rows are not new findings; reconciled UPDATEs are not new threads. Failed/Rejection counts must not reuse current `FindingObservationCounts.Accepted` as publication-eligible. Fix candidates are “planned/pending continuation”, never “applied”. Freeze rendered summary only after results are known and before its attempted-write marker; retries use that exact body. Freeze original narrative/criteria inputs earlier as now.

REST/MCP later publication does **not** mutate summary, vote or thread status. Original summary clearly remains a dated snapshot; dashboard/result shows latest decisions and receipts. Rejected/deferred decisions or later posts cannot claim a newly clean review; a new normal review refreshes PR summary/vote. This keeps pipeline concerns out of the publisher without requiring an asynchronous summary engine.

Existing test anchors: `TC/PipelineTests.cs:1268–1501` covers posted ordering, WaitingForAuthor, clean reset/configured Approved/None, criteria and questions; `TC/AutoFixPublishTests.cs:375–428` covers existing fix counts. These pin today's behavior, **not** the proposed pending-human/evidence/dated-snapshot policy.

## 6. Crash, claim, retention and compatibility contract

- Create draft payload before any approval or host mutation; create immutable intent before attempt; persist attempt before call; atomically record receipt + new-root attribution before follow-up writes. Audit after accepted call uses independently bounded cancellation, not browser disconnect token. Unknown response is not a rejected write.
- Reconcile exact old-head ROOT/UPDATE/summary/reply evidence before superseding untouched operations. Lost claim/lease blocks all mutations; read-only evidence can recover later under a new held claim. No remote atomic lock is promised: final-read-to-host-write races remain a documented host limitation.
- New run-owned pending publication envelopes protect original run/findings/decisions from pruning, including zero-fix runs and accepted/disconnected summary. Human-waiting draft data uses normal history retention, not an indefinitely held worker claim; there is no attempted external work to retain forever solely for unapproved findings. Finalization marker stays independent of diagnostics and survives history expiry.
- Worker preflight inspects pending envelope **and** fix checkpoint before marker shortcuts or newer-request arbitration. Completed source with pending SourceReviewDelivery cannot ack. Pending attempts protect queue/run retention until reconciliation; fulfilled output before marker/ack can finalize without reediting. Test both stores and restart, not helper-only recovery.
- Add additive migration for decision origin and publication envelope storage/versioning; extend existing observation JSON with candidate origin/analyzer identity, defaulting absent legacy origin to Unknown without inferring trust from labels; never rewrite applied migrations or renumber statuses. Old in-flight PR08 checkpoint snapshots/journals remain authoritative for old-format runs and drain through their existing recovery reader. New format uses run envelope authority only. Do not run both writers on the same operation.
- Historical draft attempted rows retain isolated legacy read compatibility; new writes require full evidence and missing verification metadata fails closed. Historical nonattempted rows without required evidence need a new review, not invented confirmations. Fail visibly on malformed operational history; no fallback engine/model rerun.
- Downgrade requires draining pending new/old attempts, checkpoints, scoped queue work and canonical pushed outcomes and taking a backup; it cannot safely discard operational state. Delete legacy source-layout reader only after a release/drain check. Do not delete PushedFixes: shared writers still depend on it.

## 7. Bounded implementation slices and approval acceptance

Each user-approved slice starts with failing contract tests, then implementation and independent review. Execution status and verification evidence are tracked in `cleanup-progress.md`.

1. **Candidate/decision trust and upgrade:** server-owned CandidateOrigin at separate analyzer/model ingestion, immutable per-observation propagation and verifier classification (remove rule-prefix trust); typed DecisionOrigin, reserved actors, one shared eligibility function and human/policy factories. Populated migration defaults all unproven candidate origins to Unknown; separately apply the documented known-human decision-label compatibility assumption. Test model-recorded homoglyph rules cannot gain Deterministic/bypass/auto eligibility from labels/fixers, genuine analyzer and genuine verifier results, suppressed/regressed/same-key isolation, snapshot/reopen integrity and missing/contradictory origin. Exhaust matrix across request kinds/decision origins/validation/stale heads; a policy event cannot satisfy Unverified even with human-looking actor. Preserve single/batch API trust and MCP's lack of implicit approval.
2. **Publisher parity first:** port current draft/normal finding contracts through shared Core seam; immutable ROOT/UPDATE intent and rendered actual body/anchor; existing original thread/history reused. Test duplicate same-key target substitution, closed/missing/owner/root/anchor drift before/after intent await, suggestion-display policy drift, head/claim/lease drift after final reads, accepted/disconnected invisible versus exact positive evidence, later human comments, old-head reconciliation, ROOT cannot reconcile UPDATE and vice versa, legacy reads isolated. Keep one active write implementation per format during migration.
3. **Run-owned source state/persistence:** unify begin/persist pairs, retain request kinds/carry-forward/watermarks/gate skip. Add envelope and migrate/reuse existing source shapes, not a second ledger. Test zero findings/zero fixes, source payload before first write, policy append crashes, resurrection without payload replacement, pending source journals despite persisted bit, malformed/old formats, SQLite reopen/rollback/retention and marker/ack windows.
4. **Normal graph + PR08 integration:** disabled verifier annotation without provider call; auto approvals only eligible statuses; filter automatic selection before immutable snapshot, preserve all commands and budget rules. Test mixed approved/pending findings without binding deadend, fixer cannot launder Unverified, later human publication plain-only, explicit draft never edits, exact `/fixit` scope/watermark, both modes, Resolve disabled, no Resolve verification, mixed started/untouched supersession and canonical ancestry/reply recovery under original lease.
5. **Presentation and deletion:** synchronous result counts, frozen as-of summary and conservative vote table; all mixed statuses, human rejected/deferred, disabled/failed verification, uncovered work-item criteria, duplicate suppression, CleanRunVote values and stale prior votes, publisher/summary/vote failure windows, later REST/MCP posts without summary/vote changes. Then remove DraftFindingPublisher, duplicated eligibility/intent/dispatch paths and most PublishFindingsStage finding logic. Retain thin pipeline summary/vote/triage orchestration, historical readers until drain, and active canonical pushed-fix recovery. Update DI/catalog/UI/API/MCP docs and affected fixtures in the same slices.

Risk/cost/blast radius: high, across Core stages/domain/ports, Service pipeline/worker/auth-boundary decisions/dashboard DTOs/REST/MCP, Infrastructure additive schema/retention and shared fakes/tests. Main risks are forged candidate/analyzer or human-decision provenance, accidental UPDATE substitution, reexecution after checkpoint resurrection, lost commands and false-clean votes. Net simplification is **one finding write/eligibility path and no stage pairs**, not removal of durable safety machinery. Run-owned evidence and typed origin add necessary storage; no line-count or performance savings claimed. Preserve >=95% production assembly coverage on every OS; architecture coverage exemption unchanged.

## 8. Evidence executed and approval checklist

Executed against existing Release binaries on Windows, both passed:

```bash
dotnet test tests/ReviewForge.Service.Tests -c Release --no-build --no-restore -p:CollectCoverage=false --filter 'FullyQualifiedName~DraftReviewServiceTests|FullyQualifiedName~FindingComparisonPublicationTests|FullyQualifiedName~FindingDecisionServiceTests|FullyQualifiedName~BatchFindingDecisionTests'
dotnet test tests/ReviewForge.Core.Tests -c Release --no-build --no-restore -p:CollectCoverage=false --filter 'FullyQualifiedName~ReviewFixRoutingTests|FullyQualifiedName~PipelineTests.Publish_|FullyQualifiedName~VerifyFindingsStageTests'
```

These demonstrated existing contracts at spike review, not the proposed implementation. Acceptance tests had not been implemented at that point. No fresh build, full coverage, Linux/macOS, real provider/ADO, deployment or browser verification was performed for the doc-only spike. Subsequent implementation evidence belongs in cleanup-progress.

No unresolved technical blocker requires a new framework or prototype. The user explicitly approved these business policies after independent review:

- Treat existing authenticated explicit approval boundary as Human (shared key is not physical-human proof); no SSO expansion.
- Fail closed on missing evidence, including legacy metadata; require a new review rather than implicit approval.
- Pending/deferred/human-rejected accepted findings and incomplete verification remain attention-worthy; clean None deliberately preserves stale prior vote.
- Later manual publication is plain-only and leaves dated source summary/vote unchanged; no deferred automatic fixes or hidden execution resurrection.

The separate explicit user approval opened the PR09 implementation gate. Changes to these business policies require renewed approval; commits, remote writes and deployment are not authorized by this design approval.

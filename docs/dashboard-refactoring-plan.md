# Dashboard and stage-profiler refactoring plan

Status: implemented on the user-approved current branch; automated verification passed and final review corrections were approved. Browser-specific validation remains open. See [the execution ledger](dashboard-refactoring-progress.md) for evidence and limits.

## Goal and scope

Make ReviewForge a fast review workbench: find actionable runs, decide findings without checkbox bookkeeping, publish approved draft findings explicitly, and inspect execution bottlenecks.

Apply the dashboard critique with these user-requested changes taking precedence:

- Findings use a Kanban board only, with details in a modal. Remove the queue/inspector layout and view switch rather than maintaining two experiences.
- Bulk approval, rejection, and publication do not require manually selecting cards.
- Normal and draft reviews are equally discoverable enqueue modes.
- Retain the improved inbox, typography, contextual warnings, readable summary, and execution waterfall proposed in the critique.
- Display approximate run/stage token values calculated in Razor from existing usage and user-entered rates, with explicit assumptions and coverage.
- Support keyboard-first finding decisions, next/previous navigation, and draft/normal enqueue; make command behavior discoverable and regression-tested.
- The earlier queue splitter and secondary-board recommendations are superseded by the board-only direction.

Out of scope: frontend framework replacement, new UI dependencies, pipeline redesign, persistence migrations, new detailed model-call profiles, conversation transcripts, invoice reconciliation, analytics dashboards, automatic publication after draft approval, and changes to fix authorization or git-push guards. Token costing is page-only: no new usage capture, server pricing infrastructure, diagnostic fields, per-run saved rates or review-pipeline changes. A browser-fetched public catalog and remembered per-browser model choice are explicitly allowed. This user-confirmed MVP supersedes the earlier backend pricing proposal; restoring the retired profiling collector remains out of scope.

Risk tier: high for external publication and submission interactions; medium for the presentation refactor.

## Proposed interaction contract

The implementation request accepted these defaults. The execution ledger records any implementation rulings and verification limits.

### Board and single-finding actions

- Successful draft reviews display Pending, Approved, Rejected, and Deferred columns. Columns represent human decisions, never verification or publication state.
- Cards show severity, title, compact file location, verification status, and a publication badge when relevant. Move repetitive eligibility explanations and provenance into details.
- Clicking a card opens a wide native modal. Reuse the evidence, code snippet, verification, comparison, history, and decision editor; do not build a parallel evidence implementation.
- Provide explicit Approve, Reject, Defer, and Reset actions through the card action menu and modal. Keep drag-and-drop as a shortcut, never as the only way to move a card.
- Rejection always requires a reason. Dragging to Rejected opens the reason flow and does not move the card until the save is confirmed.
- A posted finding remains in its human-decision column with a Posted badge and thread link. There is no Posted decision column. Changing a decision never retracts or closes an external thread.
- Normal-review findings are read-only. Their Findings view uses clearly labeled pipeline-outcome groups (Accepted, Filtered out, Unavailable), with publication and previously-known badges. Do not label pipeline rejection as human rejection or suggest that ordinary runs await manual approval.
- Missing/legacy payloads and active runs retain explicit unavailable/loading states and never gain mutation controls by inference.

### Bulk decisions without selection

- Put `Approve pending (N)` and `Reject pending (N)` in the Pending column header.
- N means all matching, decidable Pending findings in the loaded run, not only cards currently inside the viewport. Existing search, severity, pipeline, and publication filters define the matching set.
- With filters active, label these actions `Approve matching pending (N)` and `Reject matching pending (N)` and display the active scope. Never silently include filtered-out cards.
- Already-approved, rejected, and deferred findings are not overwritten by these actions. Use individual moves to reconsider them.
- Approval opens a compact preview of the target count, findings, and exclusions, with one `Approve N findings` confirmation. No checkbox selection is required.
- Rejection opens the existing shared-reason composer with the same automatically computed target set. Show the common reason once; reveal per-finding overrides only on request.
- Freeze IDs, expected versions, reviewed head, and scope when opening a preview/composer. Filter changes, refreshes, or another user's decisions cannot expand or silently rebase that request.
- Show blocked findings and why they are excluded. Dirty decision drafts must be reviewed or saved, not silently replaced by a bulk action.
- Preserve the existing 500-item decision-batch limit. If a target exceeds it, disable confirmation and explain how to narrow the filters; never silently truncate or submit the first 500. Automatic multi-batch writes are outside this plan.
- Show confirmed, conflicted, invalid, unattempted, and unknown outcomes explicitly. Preserve successful writes and unresolved reasons. Refresh authoritative state; do not automatically retry or substitute newer versions.
- Remove checkbox/range-selection UI once scope-based actions and publication replace every consumer. An explicit frozen request remains necessary; a persistent user-managed selection does not.

### Post approved draft findings

- Run-level action: `Post approved to Azure DevOps (N)`. N is the number of eligible approved, definitely-unposted findings across the entire loaded run, independent of board filters.
- State that scope next to the action/preview: `All approved findings in this run; board filters do not apply.`
- Opening the action creates the existing readable publication preview, with eligible entries and excluded approved entries with reasons. Require one `Post N findings` confirmation, not checkbox selection.
- To omit an approved finding, cancel the preview and move it to Deferred or another appropriate decision before opening a new preview. Do not introduce a second publication-selection state.
- The browser still sends explicit IDs and expected approval versions. Empty or omitted selections remain invalid at the API boundary; do not add a server-side implicit publish-all endpoint.
- Retain completed-draft, eligibility, current-head, PR-claim, version, duplicate-comparison, and durable publication-audit checks.
- Unknown publication outcomes are excluded and expose explicit reconciliation. Previously posted findings are excluded. Comparison results and any server-side exclusions remain visible in outcomes.
- Approval never posts. Opening a modal, refreshing, switching tabs, dragging a card, or enqueuing a draft never posts.

### Start draft or normal review

- Rename the home CTA to `New review` and the start page to `Start review`.
- Use one searchable PR picker with a deliberate selection step, followed by two equally visible mode options:
  - **Draft review:** read-only investigation; decide and publish findings manually later.
  - **Normal review:** can publish findings and apply configured, author-authorized fixes without the draft approval workflow.
- Keep Draft selected by default for safety; do not hide Normal in an Advanced disclosure.
- Choosing a PR or mode does not enqueue. The final action says `Enqueue draft review` or `Enqueue normal review`.
- Submit drafts through `POST /reviews/drafts` and normal reviews through `POST /reviews` using the existing browser-origin adapter.
- New normal submissions use `ForceReview=false`. Keep an explicit, confirmed same-head rerun action using the existing `ForceReview=true` semantics; do not turn every normal enqueue into a forced rerun.
- Draft capability failures block only draft submission unless authentication itself failed. Normal submission remains independently available under its own gates.
- Show mode-specific blocked reasons, active PR claims, and ordinary draft-PR/same-head behavior without weakening server gates. Draft-review mode and an Azure DevOps draft PR are different concepts.
- Freeze the chosen PR/mode before confirmation/submission. Prevent duplicates across both modes and navigate to the run actually accepted, even if a stale UI event changes the visible choice.
- On ambiguous submission, direct the user to run history; do not retry automatically.

### Run and stage token costs

- Keep the feature in Razor presentation only; leave workers, agents, provider adapters, usage reporting, diagnostic schemas and persistence unchanged.
- Let the user enter input/output USD-per-million rates or load OpenAI text-model prices directly from models.dev in the browser. A global-per-browser model dropdown prefills the calculator; it does not infer a run's historical model.
- Apply that one explicit rate pair to existing recorded input/output counts, using decimal arithmetic. Show run-summary and stage waterfall/table/inspector estimates.
- Label amounts approximate API-equivalent token value, not actual charges. State that mixed models, cache discounts, service tiers and other billing conditions are not accounted for.
- Sum unrounded values only for stages with both valid counts; show the priced subset and possible partial call coverage. Missing/invalid rates or counts remain unavailable, never guessed zero or total-tokens-as-input. Guard arithmetic overflow.
- Remember the selected model and cached catalog in browser storage across runs/reloads/service restarts. Fetch only on explicit Load/Refresh; show cached fetch time and preserve usable prices with a warning on failure. Manual edits clear the remembered model; manual overrides and estimates remain page-local. No server settings, saved run amounts, historical-rate guarantee or new endpoints.
- The earlier [pricing research](dashboard-costs-and-shortcuts.md) is historical background, not the MVP implementation contract. No detailed profiles or transcripts are introduced.

### Keyboard-first review and enqueue

- Provide one discoverable searchable command inventory for the active page/modal. Palette entries, visible controls, and shortcuts invoke the same guarded handlers and expose the same disabled reasons.
- Ctrl/Cmd+K opens the palette from common board, action-button, search, and findings-modal contexts. Only the active scope handles keys; background board/panes never act while a modal owns focus. Keep confirmation/rejection dialog scopes isolated rather than nesting actionable modal layers.
- Keep single-letter shortcuts opt-in, with a prominent discoverable enable preference and visible shortcut hints. Proposed map: J/K next/previous, A approve, R reject, D defer, N open New review, ? help, and / focus the active finding/PR search. Ordinary typing, editable fields, IME/composition, repeated keydown, and OS/browser reserved chords retain their behavior; the palette chord is a deliberate exception where supported.
- Enter on a card opens details. Previous/Next controls and J/K navigate the frozen matching order inside details without closing the modal or animating keyboard navigation. Home/End on navigation/card surfaces jump to first/last; do not hijack text editing or document-scrolling keys in prose. PageUp/PageDown are not advertised as finding-pagination shortcuts unless deliberately implemented and tested; the current findings set is not server-paginated.
- Reject focuses a required reason. Never let a status shortcut bypass dirty-draft, version, auth, stale-data, or in-flight-write gates. Return focus to the next valid card/heading when a decision changes its column. Confirmed save/refresh controls advance; a failed/unknown save never advances.
- Palette commands `New draft review` and `New normal review` open the enqueue flow with the mode preset. N opens New review without submitting. PR selection, mode choice, and final enqueue are usable using only the keyboard; no single-letter key immediately enqueues/publishes. Normal enqueue and same-head rerun keep their explicit confirmations.
- Scope-based bulk decision and publication commands open the same frozen previews as their buttons. No shortcut silently approves a whole column or posts external comments.
- Add realistic event-target/command integration regressions as well as unit/component tests; run the JavaScript tests explicitly in CI. A real-browser keyboard-only journey is required before claiming the complete workflow works.

## Layout and visual system

### Home / actionable inbox

- One left-aligned PR summary row showing title, repository, next action, execution outcome, and update time.
- Make `Review N findings`, `Post N approved findings`, or `Inspect failure` more prominent than the generic Needs attention badge. Base these on known counts, never turn unknown into zero.
- Execution completion and human-review completion are separate signals. A completed draft can still require decisions or posting.
- Collapse revision/run history by default when there is only one ordinary case. Keep older-revision attention items discoverable and visible in the attention view; do not discard identities or hide failures.
- Keep current bounded-history, retained-snapshot, search, scroll, and expansion behavior. Label search `Search loaded runs`; move implementation-heavy explanations into source details.
- Show readable metadata first. Use honest `PR #...` / repository-ID fallbacks when names are missing. Investigate metadata availability separately from styling; do not add per-row remote calls or fabricate names.
- Discovery recovery and source provenance become a compact service-status disclosure unless an actionable warning requires prominence.

### Board / modal

- Give the board the full work area. Four readable columns on wide screens; switch to labeled column navigation on narrower screens rather than squeezing four unusable columns or retaining a second list view.
- Use bounded card text and readable spacing. Column counts and actions stay associated with their columns.
- Modal width approximately 1120px, capped by the viewport; near-full-screen on phones. Main evidence uses 65–75-character prose lines, with wider independently scrollable code.
- Consolidate verification, decision, and publication into a compact status strip. Remove the permanent third status sidebar.
- Keep modal heading/status and decision footer stable; scroll the evidence body. Show Save/Reject state immediately and only move cards after authoritative confirmation.
- Provide Previous/Next navigation using a frozen filtered order. Respect the existing opt-in advance-after-save preference; advance only after confirmed save and successful refresh. Drag/card-menu moves do not advance.
- Escape, close button, and backdrop follow the same dirty-draft gate. Do not stack a rejection modal over a details modal: use an inline rejection editor there, or return to the board before opening the bulk composer.
- Restore focus to the originating card after close/move. If it is filtered out or gone, use the next relevant card or column heading. Preserve column scroll and filter state.
- Stable accessible names, visible focus, keyboard decision alternatives, live save feedback, adequate touch targets, and reduced-motion behavior are acceptance requirements.

### Run shell and summary

- Keep Findings, Execution, and Summary navigation. Rename Context to Summary while preserving captured provenance.
- Failed and active executions open on Execution by default; completed draft reviews open on Findings. Preserve explicit `?section=execution` links and publication-action anchors.
- Use contextual publication-check status rather than repeating a prominent unknown-head warning across unrelated tabs. A changed head or other actual publication block remains explicit at the action and in the Findings view.
- Summary leads with the review conclusion and verification limitations, bounded to readable line lengths. Acceptance criteria show labeled statuses and expandable evidence. Put hashes, model provenance, and source/target revisions in secondary metadata.
- Do not silently hide missing diagnostics or reinterpret read-only investigation as executed tests.

### Stage profiler

- Lead with recorded outcome, elapsed time, and provider-reported usage when available. Scope any aggregate as recorded usage; incomplete data is not a full total or zero.
- Bound the stage-name column around 220–280px so the waterfall receives the remaining width. Keep numeric columns aligned with tabular figures.
- Add shared intermediate time ticks/gridlines. Bar position remains elapsed start offset and length remains observed duration; do not imply progress or animate the historical chart.
- Keep the waterfall chronological. Use the existing duration table for slowest/fastest sorting; preserve unavailable, running, failed, and partial-timing representations.
- Initially select a failed stage, otherwise the longest measured stage, falling back to the first recorded stage. Restored/manual selection takes precedence and is not reset on refresh.
- Stage inspector leads with outcome, duration, and useful available usage. Put exact precision, offsets, timestamps, failure code, and correlation identifiers in Technical details. Keep copy actions and failure navigation.
- Hide inapplicable live-stage wording on terminal runs, not evidence of genuinely unavailable measurements. Keep planned stages distinctly separate from execution evidence.
- This remains a stage profiler. Do not invent per-call/tool traces or add transcript recording.

### Tokens and interaction polish

- Retain the existing dark neutral/blue direction, with semantic warning, error, and success colors; support both themes.
- Starting neutral/action tokens: canvas `#17191E`, surface `#20232A`, divider `#363C48`, foreground `#E9EBF2`, secondary `#AFB7C8`, action `#A6BAFF`. Validate contrast rather than assuming these values pass everywhere.
- Use IBM Plex Sans for UI/prose and IBM Plex Mono for code/identifiers, self-hosted with license/provenance. No runtime third-party font requests or new package dependency.
- Starting sizes: 15px interface, 16px evidence, 13px secondary metadata, 24–28px page headings. Do not rely on screenshot scaling to infer the user's zoom level.
- Flat surfaces, fewer nested borders, consistent spacing; avoid decorative gradients or KPI-card dashboards.
- Brief pointer feedback for action buttons; no displacement of data rows, animated keyboard navigation, staggered board entrances, or animated waterfall bars. Occasional modal transitions may use transform/opacity; reduced motion removes spatial effects.
- Scope Oat overrides to product surfaces, including left alignment of full-width worklist/picker buttons. Do not edit vendored Oat files or globally restyle all buttons as content rows.

## Implementation tasks

S/M/L are relative sizes, not delivery-date promises. Every task includes its regression tests and an end-to-end usable outcome; this is not a frontend-first/backend-later split.

### T01 — Scope-based bulk decisions

Estimate: M. Reliability: high. Hard dependencies: none.

- Extend `Dashboard/FindingWorkspaceState.cs` with explicit matching-Pending target calculation and immutable decision snapshots; initially retain selection-based callers so this slice can ship independently.
- Wire column actions in `Components/Dashboard/FindingBoard.razor` through the current workspace controller (`FindingQueue.razor` initially) and `Pages/RunDetail.razor.cs`.
- Reuse `RejectionComposerState`, `RejectionComposer.razor`, the shared reason/override validation, and the current batch endpoint. Add approval preview through the existing dialog primitive.
- Preserve structured partial results and unresolved intent independently of checkbox selection.
- Tests: `FindingWorkspaceStateTests`, `FindingBoardTests`, `RejectionComposerStateTests`, `RunDetailPageTests`, and existing batch endpoint tests.

Done when: unfiltered and filtered Pending sets can be approved/rejected without checking cards; preview membership/versions are frozen; reasons, dirty drafts, 500-item limit, stale/auth states, conflicts, and unknown results have explicit tested outcomes.

### T02 — Post all eligible approved draft findings

Estimate: M. Reliability: high. Hard dependencies: none.

- Replace `_Selected` as the publication source in `RunDetail.razor(.cs)` with an explicit run-wide approved/eligible target snapshot.
- Reuse `PublicationPreviewItem`, `RunPublicationConfirmation.razor`, the browser client, and existing publication/reconciliation endpoints.
- Update count, wording, exclusions, focus return, and partial-result presentation. No new publish-all endpoint or API default.
- Tests: `RunDetailPageTests`, `PublicationPreviewItemTests`, `FindingComparisonPublicationTests`, and relevant browser adapter tests.

Done when: one run-level action previews/posts all eligible approved findings regardless of board filters; excluded/unknown/posted findings and version/head changes are handled visibly; opening/canceling never posts; the API still rejects missing selections.

### T03 — Board-only findings with modal evidence

Estimate: L. Reliability: low until browser focus/drag behavior is exercised. Hard dependencies: T01, T02.

- Replace the queue/inspector shell with a board workspace; rename `FindingQueue.razor` to a board-neutral workspace name and update all references.
- Reuse `FindingBoard`, `RunFindingCard`, `FindingEvidence`, `FindingDecisionEditor`, and `WorkbenchDialog`; add only the concrete finding-details modal composition needed.
- Remove persistent status-sidebar geometry; add compact status, stable modal footer, next/previous, dirty-dismiss gates, and return-focus handling.
- Make read-only ordinary/legacy behavior explicit; use distinct pipeline-outcome labels for normal reviews.
- Remove checkboxes, range selection, view toggles, queue-width preference UI, and their dead state only after T01/T02 replace all consumers. Replace failure bookkeeping formerly stored in Selected with the existing explicit outcome/request state.
- Update `dashboard-board.js`, `dashboard-commands.js`, `dashboard-dialog.js`, and `dashboard-queue.js` as required; delete queue-only code/tests when no consumers remain. Ignore obsolete localStorage queue-width values; do not clear unrelated preferences.
- Tests: board, command, decision-editor, finding-review presentation, run-detail, dialog, and workspace-state suites; JS board/dialog/commands/queue tests migrate to the surviving interactions.

Done when: Findings has exactly one board UI, details open only in the modal, every single/bulk decision works without manual selection, mobile/keyboard alternatives remain usable, dirty drafts survive safe navigation, and no obsolete queue consumers remain.

### T04 — Actionable PR inbox

Estimate: M. Reliability: low for metadata availability, high for layout. Hard dependencies: none; T02 is a soft dependency for final publication wording.

- Update `Pages/Dashboard.razor`, `Dashboard/RunWorklist.razor`, presentation/grouping helpers, and scoped worklist CSS.
- Fix inherited button centering, elevate titles/repositories/actions, summarize singleton history, and preserve older-revision attention.
- Compact discovery/source details and move logout/theme/help into secondary shell controls without changing authentication semantics.
- Inspect `RunWorklistQueryService`, `RunWorklistGrouping`, and `RunSourceMetadataService` for missing names. Reuse bounded cached metadata or show honest fallbacks; record adapter/source gaps rather than inventing UI enrichment.
- Tests: dashboard component/presentation/query, grouping/history/refresh, and JS worklist navigation tests.

Done when: each PR can be scanned left-to-right for identity, next action, execution outcome, and update; unknown counts are not zero; search/history retention and existing identities/deep links are preserved.

### T05 — First-class draft and normal enqueue

Estimate: M. Reliability: high. Hard dependencies: none.

- Update `Pages/StartReview.razor`, generalize/rename `DraftPrPicker.razor`, and update home/nav entry points.
- Separate PR selection from enqueue; expose both modes and mode-specific explanations/capabilities.
- Reuse browser client submission methods and the existing submission service. Distinguish ordinary enqueue from explicit same-head rerun rather than blindly reusing the force-rerun button.
- Reuse/generalize the existing per-PR pending-action state only where needed for shared duplicate prevention. Do not make ordinary availability depend on successful draft-capability retrieval.
- Keep explicit normal-run external-write confirmation, using the existing confirmation surface. Retain the separate forced-rerun confirmation.
- Tests: `StartReviewPageTests`, `DashboardRerunTests`, browser client tests, submission/auth/gate tests, and mode-change race tests.

Done when: both modes are visible and enqueue through the correct endpoint; normal defaults to non-force, explicit rerun remains force, draft-disabled does not disable normal, duplicate/ambiguous requests do not replay, and navigation follows the accepted request identity.

### T06 — Stage-profiler hierarchy and waterfall

Estimate: M. Reliability: high. Hard dependencies: none.

- Refine `RunExecutionView.razor`, `StageExecutionPresentation.cs`, scoped execution CSS, and `dashboard-execution.js`.
- Add available-data summary, bounded label track, shared ticks/gridlines, contextual inspector details, and initial failed/longest-stage selection.
- Keep duration sorting in the table, preserve keyboard/copy/failure navigation, and retain explicit partial/unknown measurements.
- Tests: `StageExecutionPresentationTests`, `StageExecutionComponentTests`, `ReadableUnitsTests`, run-detail routing tests, and `dashboard-execution.test.mjs`.

Done when: measured bars remain correctly aligned for short, long, zero-duration, running, partial, and failed stages; the most useful stage is selected initially without stealing later selection; terminal runs do not show inapplicable live-stage text.

### T07 — Run summary and contextual guardrails

Estimate: M. Reliability: high. Hard dependencies: none; T02/T03 are soft ordering preferences for consistent shell/status wording.

- Update `RunDetail.razor(.cs)` and `RunContextView.razor`; rename Context to Summary in visible navigation and component naming where appropriate.
- Constrain prose, structure acceptance criteria/status/evidence, and disclose technical provenance separately.
- Make publication warnings contextual while preserving actual blockers. Scope human-decision counts to the relevant draft-review workspace.
- Preserve execution query links, publication anchors, navigation locking, and independent durable completion behavior.
- Tests: run-detail/presentation/evidence suites; add focused summary-component tests using existing shared fake conventions.

Done when: a user can read the review conclusion and verification limits before technical provenance; blocked publication is explicit; missing context remains honest; explicit navigation links and unsaved-state protection work.

### T08 — Cohesive visual and interaction pass

Estimate: M. Reliability: low until real-browser validation. Hard dependencies: T03–T07, T10, T11.

- Apply the final shared tokens/type scale in `dashboard-oat-theme.css`, and consolidate obsolete geometry/overrides in `dashboard.css`.
- Add self-hosted font assets/license and font declarations; retain suitable fallback fonts.
- Polish board/card/modal hierarchy, light/dark states, focus, touch targets, high zoom, pointer feedback, and reduced motion. Do not animate data refreshes or keyboard navigation.
- Reuse existing Oat/density/theme/dialog tests; extend them for retained semantics rather than preserving obsolete queue selectors.

Done when: the complete journey is coherent at 1440px and 1920px desktop widths, an intermediate/tablet width, and 390px/320px narrow widths; 200% zoom does not hide essential actions; contrast/focus/motion requirements are checked in both themes.

### T09 — Whole-flow verification, cleanup, and documentation

Estimate: M. Reliability: low until authorization/environment for live checks is available. Hard dependencies: T01–T08, T10, T11.

- Update `docs/dashboard.md` and relevant README guidance for board-only review, bulk scope, normal enqueue, explicit publication, batch limits, and remaining deployment gaps.
- Remove obsolete selection/queue wording, CSS, modules, test fixtures, and component references; retain regression coverage of the safety behaviors they previously tested.
- Run authorized build/test/coverage and browser checks below. Do not lower the 95% production-assembly coverage gates or add coverage exclusions for UI logic.
- Record evidence and remaining gaps. Release only when external-write, auth, focus, and partial-failure checks are satisfactory.

Done when: authorized verification passes, coverage gates remain intact, documented behavior matches implementation, and no unresolved critical publication/submission regressions remain.

### T10 — Run/stage token-cost estimates

Estimate: S. Reliability: high for arithmetic; browser layout remains unverified. Hard dependency: T06.

- Keep nullable calculator rates in `RunExecutionView.razor`; use existing diagnostics without changing their capture or storage. `TokenPricePicker` owns the model/manual controls and browser module.
- Keep decimal calculation/formatting in `TokenCostView.razor` and render the same assumptions in the summary, waterfall, table and inspector.
- Price valid input/output pairs only, display priced-stage coverage, preserve zero vs unavailable, and reject negative/overflowing values.
- Preserve calculator rates during polling and restore the remembered browser model for another run. `dashboard-prices.js` fetches a fixed public URL without credentials/referrer, validates bounded OpenAI text prices, and stores only selected model/catalog/fetch time. No server catalog/cache/configuration service.
- Add component/JS tests for rates, arithmetic, read-only diagnostics, model restoration/prefill, explicit refresh, stale/failure/storage-denial states, request disposal and asset publication. Keep backend files unchanged.

Done when: entered/model-prefilled rates recalculate existing run/stage usage, the selected model/catalog survive in browser storage, approximation/freshness limits are explicit, and execution/server persistence remain unchanged.

### T11 — Keyboard-first commands and enforced regression coverage

Estimate: L. Reliability: low until real-browser event/focus validation. Hard dependencies: T03, T05.

- Replace the fragmented help-only experience with a searchable active-scope command palette, reusing existing guarded handlers rather than duplicating save/enqueue/publication logic. Keep a small concrete command inventory; no new keyboard framework.
- Update `dashboard-commands.js`, board workspace/modal components, shared header, and start-review page for modal-aware routing, common-control palette activation, opt-in single-letter hints, keyboard finding navigation, and keyboard-only PR/mode/enqueue.
- Preserve guarded rejection, dirty-draft dismissal, no background actions, no repeat-triggered writes, no automatic retry, and no submit/post merely from opening a palette or choosing a navigation command.
- Expand command/modal/start-page/component tests to join real target shapes to command callbacks, including nested card controls, search fields, the details modal, body-level focus, scope switches, and ordinary action buttons. Keep pure JS tests for IME, editable targets, Ctrl/Meta, disposal, and disabled commands.
- Add explicit JavaScript execution to `.github/workflows/ci.yml` with an available pinned test runtime; keep current Windows/Ubuntu .NET coverage gates. Existing `.mjs` files are currently outside the demonstrated CI invocation.
- Perform an authorized trusted-HTTPS browser journey: open palette, enable hints, traverse/decide/reject findings, protect a dirty draft, navigate columns/modal, and enqueue both modes without pointer input. No live Azure DevOps writes unless separately authorized.

Done when: documented keys and palette actions perform the intended active-scope action from realistic focus contexts, the whole review/enqueue journey is keyboard-usable, regression tests run in CI, and browser evidence or precise remaining gaps are recorded.

## Dependencies and delivery order

Hard dependency graph:

- T01 + T02 -> T03: board-only migration requires selection-free decisions/publication and replacement outcome bookkeeping.
- T03 + T05 -> T11: final keyboard workflow needs the modal board and unified enqueue surfaces.
- T06 -> T10: the page-only calculator integrates with the revised stage-profiler view.
- T03–T07 + T10 + T11 -> T08: final visual consolidation covers the delivered screens and cost/shortcut states.
- T01–T08 + T10 + T11 -> T09: final integrated verification/doc cleanup requires the complete flow.

Critical dependency branches: T01/T02 -> T03 -> T11 -> T08 -> T09; T06 -> T10 -> T08 -> T09. T05 also gates T11. Actual task durations determine the elapsed-time critical path.

Recommended single-engineer order: T01, T02, T03, T05, T11, T04, T06, T10, T07, T08, T09. Apply adequate styling/accessibility in every slice; T08 is polish, not a deferred usability layer.

## Validation and acceptance scenarios

The user authorized restore, build, and all tests during implementation. Full .NET suite/coverage and dashboard JavaScript checks passed, with evidence recorded in [the execution ledger](dashboard-refactoring-progress.md). The earlier [investigation](dashboard-costs-and-shortcuts.md) records the pre-implementation baseline, not the current feature state. Real-browser and live Azure DevOps checks remain unperformed.

- Given matching Pending findings and no checked cards, when bulk approval is confirmed, then exactly the frozen matching identities/versions are submitted and no publication occurs.
- Given active filters and offscreen matching cards, when a column bulk action opens, then all matching cards are counted, filtered-out cards are excluded, and the scope is visible.
- Given a bulk rejection, when a shared reason and optional overrides are confirmed, then every submitted finding has a valid effective reason; closing/conflicts never silently discard unresolved text.
- Given more than 500 targets, when previewing a decision batch, then confirmation is blocked with an explicit limit message and no partial hidden batch is sent.
- Given approved findings across visible and hidden columns/filters, when publication opens, then all run-wide eligible approved findings are previewed without selection; excluded approved findings have reasons.
- Given a changed approval version/head, stale data, claim loss, or duplicate detected during posting, when confirmation executes, then existing server guards prevail and the result is visible without automatic retry.
- Given an unknown publication outcome, when the user returns, then reconciliation is available and the uncertain finding cannot be blindly reposted.
- Given a modal with an unsaved rejection draft, when Escape/backdrop/close/navigation is attempted, then the same draft-protection policy applies; confirmed saves are not undone.
- Given a moved or filtered-out card, when its modal closes, then focus returns to a connected logical board target without losing scroll/filter context.
- Given a disabled/unavailable draft capability and a valid authenticated normal-review path, when Normal is chosen, then normal enqueue remains available under its own guards.
- Given normal enqueue versus explicit same-head rerun, when each is confirmed, then only the rerun sends ForceReview=true; selecting PR/mode alone sends neither request.
- Given ordinary or legacy findings, when Findings opens, then read-only state and pipeline/human distinctions are clear and no draft-only mutations are available.
- Given partial diagnostic measurements, when inspecting the profiler, then unknown remains unknown, planned stages are not rendered as executed, and no full token total is fabricated.
- Given entered input/output rates and recorded stage usage, when displaying estimates, then decimal values use those counts/rates and the run sums unrounded valid stage amounts.
- Given missing/negative/overflowing rates or usage, when displaying estimates, then unavailable stays distinct from zero and priced-stage coverage is visible; total tokens are never substituted for input.
- Given mixed-model or subscription usage, when showing an estimate, then it is labeled approximate API-equivalent value with one-rate/cache/tier limitations, not an actual bill.
- Given a diagnostic refresh, then entered rates remain; changing runs restores the saved browser model, while unsaved manual overrides clear. No estimates/rates are saved with runs and diagnostics/execution remain unchanged.
- Given cached prices or a service restart, then the saved model restores without a fetch; explicit Refresh updates its rates, failures keep cache with a warning, and a removed model never silently substitutes another.
- Given focus on a card, ordinary action, search field, or active finding-details modal, when invoking the palette chord, then only the active permitted scope opens commands and no background action executes.
- Given opt-in single-letter keys and a modal finding, when navigating or deciding, then next/previous/status work in that modal, rejection requires a reason, and dirty/failed/unknown saves do not silently advance or overwrite work.
- Given the start page reached by keyboard command, when selecting a PR/mode and confirming enqueue using only the keyboard, then exactly the intended draft/normal request is sent with the appropriate force semantics; opening the flow alone sends nothing.

Verification commands for later authorized execution:

```bash
dotnet build
dotnet test tests/ReviewForge.Service.Tests /p:CollectCoverage=true
node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs
dotnet test
```

Require existing Windows and Ubuntu CI coverage evidence. Use a configured, trusted-HTTPS local host for authorized real-browser keyboard, pointer, touch, modal/focus, dark/light, reduced-motion, zoom, and responsive checks. bUnit/JS unit tests alone do not prove browser layout or focus correctness. Do not add a browser-test framework merely for this refactor.

Live Azure DevOps writes require a separately authorized test PR. Use existing fakes for routine endpoint tests; never post test comments or run normal reviews against a real PR without that authorization.

## Decisions and unknowns before implementation

- D01 — Accepted with implementation: approve/reject matching Pending findings; publication covers all eligible approved findings in the run regardless of filters.
- D02 — Accepted with implementation: Draft is the default visible mode, Normal is equally prominent, and explicit same-head rerun is separate from normal enqueue.
- U01 — Implementer, during T04: determine whether missing titles/repository names are absent upstream, unavailable cached inventory, or dropped projection data. Fix only an evidenced local projection issue in this scope; retain clear fallbacks otherwise.
- U02 — Implementer, before T08 sign-off: verify font licensing/assets and final type/contrast choices in the actual browser and both themes.
- U03 — Implementer and product owner, before T09: arrange remaining full-suite/coverage and browser checks and, only if needed, a separately authorized disposable Azure DevOps test PR for live publication/submission checks. Focused shortcut/component tests have already passed; this is not browser/coverage evidence.
- D03 — Accepted MVP correction: token costing is plain Razor functionality using existing usage and user-entered rates, not backend accounting. Remove the earlier server catalog, capture, persistence and execution changes.
- D04 — Accepted extension: fetch current model prices in the browser, prefill a single model dropdown for all runs, and remember selection/catalog per browser (not shared across users). Explicit refresh and cached fetch time keep staleness visible.
- U05 — Accepted with implementation: opt-in N/New review and modal-aware J/K/A/R/D map, with palette/native-control alternatives. Real-browser validation remains open.

## Risks and mitigations

- Bulk scope could surprise users — medium likelihood / high impact. Explicit filtered-vs-run-wide labels, frozen previews, counts, and exclusions; never implicit API publish-all.
- Removing Selected could erase unresolved-operation bookkeeping — medium / high. Preserve immutable requests, per-item outcomes, and rejection drafts before deleting selection consumers.
- Modal migration could regress dismissal, focus, or draft protection — medium / high. Reuse guarded dialog behavior, avoid nested modal flows, and verify in a real browser.
- Normal review can publish or perform configured fixes — medium / high. Plain-language mode warning, deliberate final enqueue, existing authorization/gates, separate force-rerun semantics.
- Ordinary pipeline outcomes could be confused with human decisions — medium / medium. Explicitly different read-only grouping and labels, never reuse human Rejected as pipeline rejection.
- Metadata/diagnostics may remain incomplete — high / medium. Honest unknowns and fallbacks; do not mask gaps with styling, remote per-row enrichment, or invented telemetry.
- Oat defaults or stale queue preferences may affect geometry — medium / medium. Scoped overrides, remove queue-width consumption, preserve unrelated preferences, and validate both themes/responsive layouts.
- A single entered rate pair could misstate mixed-model/cache/tier costs — high / medium. Explicit approximation/coverage labels, no saved historical-price claim, decimal arithmetic and distinct unavailable/zero states; the calculator is not billing.
- Keyboard commands could act on background findings or submit twice — medium / high. Active-scope routing, guarded shared handlers, dirty-draft protection, repeat suppression, explicit write confirmations, realistic event tests, and JavaScript CI enforcement.

Recheck the working tree before implementation and leave unrelated changes untouched. Database initialization and migrations are outside this plan.

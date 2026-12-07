# Dashboard refactoring execution ledger

## Authorization and workspace

- User approved implementation on the current `main` branch, preserving existing planning documents, and approved restore, build, and all tests.
- Work is in place at `D:/pvt/repos/reviewforge`; no worktree, commit, push, merge, or live Azure DevOps writes.
- Source plan: [dashboard-refactoring-plan.md](dashboard-refactoring-plan.md). The implementation request accepts filtered Pending bulk decisions, run-wide approved publication, Draft default, and opt-in keyboard shortcuts.

## Baseline diagnosis

The baseline full run failed in `Different_heads_in_same_repo_complete_concurrently` while its isolated run passed. Delaying the second HTTP submission by 300 ms reproduced the failure with production code unchanged: sequential submissions were assumed to overlap a 150 ms fake clone delay.

Replaced the timing window with a test-owned asynchronous gate via the shared fake's `BeforeClone` hook. Both clone calls must arrive; cleanup releases the gate, and active-clone accounting uses `finally`. Removed the experimental delay. The focused test and full Service project passed after this change.

## Rulings and interface decisions

- Explicit IDs/versions remain mandatory at mutation APIs. Removed user-managed selection UI/state; immutable request/results and rejection intent retain unresolved outcomes instead.
- T01/T02/T03 are reviewed as one integrated board mutation surface: intermediate selection compatibility was removed only after the new bulk/publication surfaces existed. Selection-specific tests were replaced with frozen-scope, modal, filtering, partial-outcome, and explicit-publication regressions; retained endpoint safety tests were migrated rather than bypassed.
- Board display, counts, previews, and batch snapshots now share the effective finding collection, including client-local unknown publication outcomes.
- Frozen modal review order is shared with confirmed-save advancement. Outside details, commands must target a matching visible card; filters reconcile focused identity.
- One command inventory supplies shortcut bindings and palette actions. JavaScript owns palette Enter activation so composition/repeat guards apply at the actual event boundary. It refuses to activate results whose rendered query lags the input on an interactive-server connection.
- Innermost visible page/modal scope owns events independently of document-listener registration order; no background mutation behind another modal.
- Final whole-branch review found a palette/details focus handoff defect. Failing-then-passing regressions now cover palette input, Escape/Ctrl+K, details navigation and board-card return. Scoped shortcut preferences synchronize in memory; both palettes refresh their toggles. Focused independent recheck approved with no remaining blockers.
- Local text files use repository-required LF endings; bundled license provenance records the normalized file hashes.
- User clarified T10 should be plain Razor functionality, not backend accounting. The MVP now applies page-entered input/output USD-per-million rates to existing token diagnostics and shows approximate recorded-subset values.
- Removed the earlier catalog/port/fake, aggregate model/cache capture, diagnostic cost fields, saved snapshots, worker pricing, provider adapter changes and journal-behavior changes, plus their feature-only tests. Core/Infrastructure and review execution files match the original baseline again; unrelated dashboard work and the concurrency-test correction remain.
- User subsequently requested API-prefilled prices and confirmed per-browser persistence. `TokenPricePicker`/`dashboard-prices.js` load OpenAI text prices from models.dev on request, remember the selected model/catalog in browser storage, and restore it for other runs/reloads/service restarts. Refresh failures retain cached prices with a warning; manual edits clear the remembered model.
- No rates/estimates are saved with runs or on the server. The same explicit rates apply to all stages; model/cache/tier adjustments and historical pricing guarantees are intentionally excluded. Missing/negative/overflowing values stay unavailable; zero remains zero.
- The new Execution-page regression first failed because the rate inputs did not exist, then passed with page-only arithmetic and read-only diagnostics. Component regressions cover partial/empty/large usage, changing rates, polling and clearing rates for another run.

## Tasks

| Task | Implementation | Evidence / review |
| --- | --- | --- |
| Baseline diagnosis | Implemented | Timing-window experiment failed as predicted; gate-based focused/full Service tests pass |
| T01 Bulk decisions | Implemented | Frozen filtered Pending targets, exclusions, 500 limit, shared rejection reasons, per-item results; independent review corrections regression-tested |
| T02 Approved publication | Implemented | Run-wide approved targets ignore filters; explicit preview/versions/head/claim/unknown guards retained; scoped review found no defect |
| T03 Board/modal | Implemented | Queue/selection/width module removed; read-only ordinary groups, lazy modal, protected drafts and frozen navigation; focused tests pass |
| T04 Inbox | Implemented | Singleton summaries, explicit history, next actions, retained older attention; grouping/retention tests migrated |
| T05 Review enqueue | Implemented | Draft/normal deliberate enqueue, nonforce normal vs explicit forced rerun, independent capabilities and cross-mode lock; independent scoped review approved |
| T06 Stage profiler | Implemented | Shared ticks, chronological waterfall/table sorting, failed/longest/restored selection, technical details; focused tests pass |
| T07 Summary/guardrails | Implemented | Bounded conclusion/limits/criteria/provenance; contextual head warnings; retained navigation locks |
| T08 Visual polish | Implemented | Self-hosted licensed Plex fonts, responsive board/modal, flat surfaces, static contrast assertions and CSS bundler validation pass; live rendering not yet verified |
| T09 Whole-flow verification/docs | Automated checks/docs complete; browser gate open | Public and component documentation migrated; full integrated gates and independent review/recheck pass; browser-specific checks remain explicitly unverified |
| T10 Cost estimates | Implemented, browser-only picker + calculator | Existing usage + entered/model-prefilled rates, persistent browser selection/catalog, explicit refresh, decimal estimates and coverage; no backend changes; focused component/JS tests pass |
| T11 Keyboard-first commands | Implemented | Shared handlers, searchable scoped palettes, opt-in shortcuts and enqueue navigation; JavaScript suite enforced by CI; review corrections regression-tested |

## Final automated verification

- Locked restore passed during integrated verification.
- `dotnet build --no-restore -warnaserror` passed with no warnings or errors after the page-only MVP simplification.
- `dotnet test --no-build --no-restore -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura` passed across the complete solution, including architecture tests, after the MVP simplification. Line coverage after the browser picker extension: Core **95.55%**, Infrastructure **95.47%**, Service **97.66%**. No coverage thresholds were reduced.
- `bun test ./tests/ReviewForge.Service.Tests/dashboard-*.test.mjs` passed after the focus/preference and browser-price-picker changes. Native Node is not on PATH; CI explicitly installs Node 24 and runs the suite on both existing OS legs.
- `bun build ./src/ReviewForge.Service/wwwroot/dashboard.css ./src/ReviewForge.Service/wwwroot/dashboard-oat-theme.css --outdir /tmp/reviewforge-css-check` passed and resolved the local font assets. This validates parsing/bundling, not visual layout.
- Independent enqueue review approved; board/keyboard findings and the final whole-branch focus finding received regression-tested fixes. The focused final recheck approved with no blockers. The earlier backend-pricing review is superseded by the user's page-only MVP correction.
- Public models.dev GET and permissive CORS headers were observed; the production parser accepted the downloaded current catalog fixture and restored a saved selection. No real-browser fetch/rendering was exercised. The source remains a community list-price reference, not a billing authority.
- `git diff --check` passed for working changes. Existing staged license whitespace was left untouched. Core/Infrastructure, review-worker, pipeline, adapter-registration and their original tests have no remaining diff; searches find no new backend pricing/capture/diagnostic-cost types. Font and normalized license hashes match the recorded provenance.

## Open verification / risks

- No live browser/service, physical touch/assistive technology, or Azure DevOps submission/publication checks. Native focus, modal reflow, and full keyboard journeys still need browser-specific evidence.
- The calculator intentionally uses one entered rate pair and cannot account for mixed models, cache discounts or service tiers. It estimates API-equivalent value, not subscription charges; no historical price guarantee.
- Preserve all historical profiling contracts; the page-only calculator neither changes capture nor re-enables the retired collector.

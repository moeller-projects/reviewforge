# Dashboard token pricing and keyboard verification

Checked: 2026-12-07 UTC. Decision: extend the dashboard refactoring plan with transparent run/stage cost estimates and a genuinely keyboard-first review workflow. No application code was changed for this investigation.

> Historical research: the backend-pricing proposal below was superseded by the user's
> page-only MVP decision. The delivered calculator uses existing token diagnostics and rates
> entered in Razor or prefilled from a browser-fetched models.dev catalog. The user confirmed
> per-browser selection/catalog persistence; no new execution metadata or per-run prices/estimates
> are saved on the server.
> See [the current plan](dashboard-refactoring-plan.md#run-and-stage-token-costs).

## Public pricing sources

### Recommended starting point: models.dev

- Public endpoint: <https://models.dev/api.json>. An unauthenticated GET succeeded during this investigation. Its maintainers document `cost.input`, `cost.output`, `cost.cache_read`, and `cost.cache_write` as USD per million tokens. Source: <https://github.com/anomalyco/models.dev#api-reference>.
- It is a community-maintained catalog, not an OpenAI billing authority. Use a provider/model-specific match and retain the source and retrieval timestamp. Source: <https://github.com/anomalyco/models.dev#readme>.
- The current source schema supports conditional pricing, including service-tier multipliers and context thresholds. The flat v1 price fields cannot be assumed to fully represent every conditional rate. Source/schema example: <https://github.com/anomalyco/models.dev/blob/dev/providers/openai/models/gpt-5.toml> and <https://github.com/anomalyco/models.dev#api-reference>.
- Codex subscription providers are not in the stable v1 catalog. The maintainers expose opt-in subscription providers through an experimental v2 endpoint; do not silently assume a stable v1 OpenAI model entry represents Codex subscription billing. Source: <https://github.com/anomalyco/models.dev#experimental-v2>.

Recommendation: use the stable public catalog for explicitly labeled standard list-price estimates where the applicable rate is representable. Treat unsupported pricing conditions or unknown model mappings as unpriced, rather than silently using a similar model or rate. Do not depend on the experimental subscription API for the initial implementation.

### Alternative: OpenRouter

- Public endpoint: <https://openrouter.ai/api/v1/models>. An unauthenticated GET succeeded during this investigation. Source/contract: <https://openrouter.ai/docs/api/api-reference/models/list-all-models-and-their-properties>.
- Pricing fields include prompt/input, completion/output, and optional cache/request/other units. Values are USD per token/request/unit, not already USD per million tokens. Multiply token rates by 1,000,000 for the display. Source: <https://openrouter.ai/docs/guides/overview/models>.
- These are OpenRouter's model/routing prices. They are authoritative for that service's advertised catalog, not proof of the direct OpenAI or Codex account's final bill. Source: the same OpenRouter pricing contract and OpenAI's separate pricing documentation, <https://developers.openai.com/api/docs/pricing>.

Recommendation: do not add a second automatic pricing fallback. ReviewForge currently uses direct OpenAI and Codex adapters, not OpenRouter. Keep this as a documented alternative, or use it if an OpenRouter adapter is introduced separately.

### OpenAI and Codex billing distinction

- OpenAI's documented Models API lists identity/availability metadata, not token prices. No public machine-readable unit-pricing endpoint was established by this investigation. Sources: <https://developers.openai.com/api/reference/resources/models/methods/list> and <https://developers.openai.com/api/docs/pricing>.
- Codex documentation explicitly distinguishes ChatGPT included usage, purchased credits/usage-based billing, and API-key billing. API-key sessions use separate API pricing; API prices do not estimate included tasks. Source: <https://developers.openai.com/codex/pricing/>.

Display `Estimated API token cost` for direct API estimates and `API-equivalent token value` for OAuth/subscription executions. Neither is an invoice or an inferred charge against the user's subscription. Actual purchased-credit or usage-based Codex charges require that billing basis to be captured and priced explicitly; they are not established by knowing a model name alone.

## What the repository currently records

- `Core/Domain/TokenUsageDiagnostic.cs` retains nullable input, output, and total tokens. It does not retain cached-input counts or provider/model identity.
- `Core/Pipeline/ReviewContext.cs` accumulates usage by stage and emits model provenance as `unavailable` in the diagnostics snapshot. Pricing the full stage using today's global model option would therefore be an inference, not captured provenance.
- `Infrastructure/Chat/ChatClientFactory.cs` supports separate Full/Fast model configurations and OpenAI/Codex providers. A stage/run must not be assumed to have one model.
- `Infrastructure/Chat/ResponsesResponseMapper.cs` already extracts cached-input usage from the provider. Preserve that safe numeric field through aggregate usage capture instead of reconstructing it from total tokens.
- `Core/Reasoning/NativeReviewAgent.cs` observes provider usage, including streaming usage. Any extension must prove it does not double-count cumulative updates or synthetic responses, and must mark missing/failed-attempt usage honestly.
- `docs/model-profiling.md` describes historical call profiles only. New executions intentionally have no detailed call profile/transcript. Do not revive the legacy collector or reinterpret its null monetary fields as estimates.

Required design: nullable, content-free stage aggregates grouped by safely normalized provider/model and applicable price basis, plus a pinned rate snapshot and coverage. Persist only bounded diagnostic metadata, not prompts, messages, tool arguments, endpoints, credentials, or per-call conversations. Keep durable execution completion independent of these diagnostics.

For supported ordinary text pricing, if cached tokens are included in input tokens:

```text
estimated USD = (
    (input tokens - cached input tokens) * input USD per 1M
    + cached input tokens * cached-input USD per 1M
    + output tokens * output USD per 1M
) / 1,000,000
```

This formula is conditional on known valid counts and an applicable captured rate. It does not price unknown cache use, tier/context surcharges, cache writes, tools, images, taxes, discounts, or subscription allowances. Do not add reasoning tokens again when already included in billed output. Sum unrounded decimal amounts across supported model/rate buckets; label partial priced amounts as partial and never as the entire run cost.

## Existing keyboard behavior and tests

### Present and covered at unit/component level

- Arrow Up/Down navigates findings, Enter inspects, Space selects in the current selection-based UI, `/` searches, and Ctrl/Cmd+K opens the local command/help surface when its scope accepts the focused target.
- J/K, A approve, R reject, D defer, and ? help are opt-in single-letter commands. Defaults intentionally leave single-letter commands disabled.
- Rejection reveals a required reason before saving; decision commands respect unsaved drafts, disabled/stale/authenticated state, and versioned saves. Approval is separate from publication.
- Worklist arrows, Home/End, group expansion, native link activation, and execution-stage keyboard navigation have JavaScript tests.
- Modal Escape/cancel, focus return, disconnected help dismissal, listener disposal, and native/Oat close behavior have JavaScript tests. Component tests separately cover command callbacks, saves, draft retention, navigation locking, and submission races.

Sources: `tests/ReviewForge.Service.Tests/dashboard-commands.test.mjs`, `dashboard-worklist.test.mjs`, `dashboard-execution.test.mjs`, `dashboard-dialog.test.mjs`, `dashboard-dialog-native.test.mjs`, `dashboard-oat-commands.test.mjs`, `FindingCommandTests.cs`, `FindingBoardTests.cs`, `RunDetailPageTests.cs`, `StartReviewPageTests.cs`, and `DashboardRerunTests.cs`.

### Verified limitations

1. `dashboard-commands.js` returns early for ordinary buttons/links/summaries outside finding rows in findings mode. Ctrl/Cmd+K from such an action button does not open commands. Editable fields also retain the chord rather than opening the local palette. Existing tests deliberately enforce native-control exclusions; they do not prove a global command palette.
2. The same listener suppresses every command whenever any `dialog[open]` exists. A modal-based findings redesign cannot simply reuse this listener unchanged and expect A/R/D or J/K to work inside details.
3. There is no New review/enqueue command in the current dispatcher/start page, and no N shortcut. Existing enqueue tests exercise buttons/component events and endpoints, not an end-to-end keyboard enqueue flow.
4. Finding navigation has no Home/End/PageUp/PageDown mapping. Home/End support belongs to the worklist and execution-stage navigation, not finding paging. A finding run currently exposes a loaded set, not server-side finding pagination.
5. The findings command/help surface is a button list, not a searchable application-wide command palette. Command names, handler behavior, and JavaScript shortcut mapping are maintained in separate places.
6. Existing JavaScript tests use handcrafted DOM fixtures; bUnit tests invoke callbacks or click component controls. They do not prove that a real key event travels through the browser DOM into the correct Blazor handler with correct focus.
7. `.github/workflows/ci.yml` runs .NET build/test/coverage. The service test project has no JavaScript runner target, and no invocation of the separate `.mjs` suite was found in the current workflows. Add an explicit JavaScript test step so those regressions gate CI.

Sources: `src/ReviewForge.Service/wwwroot/dashboard-commands.js`, `Components/Dashboard/FindingQueue.razor`, `Components/Pages/Dashboard.razor`, `Components/Pages/StartReview.razor`, `Components/Dashboard/RunExecutionView.razor`, `.github/workflows/ci.yml`, and `tests/ReviewForge.Service.Tests/ReviewForge.Service.Tests.csproj`.

## Verification performed

The following focused component/service commands passed. Coverage collection was not enabled; this is not evidence that the full production coverage gate passed.

```bash
dotnet test tests/ReviewForge.Service.Tests --no-restore --filter 'FullyQualifiedName~FindingCommandTests|FullyQualifiedName~FindingBoardTests|FullyQualifiedName~FindingWorkspaceStateTests|FullyQualifiedName~RunDetailPageTests|FullyQualifiedName~StartReviewPageTests|FullyQualifiedName~DashboardRerunTests' --logger 'console;verbosity=minimal'

dotnet test tests/ReviewForge.Service.Tests --no-build --no-restore --filter 'FullyQualifiedName~DashboardComponentTests|FullyQualifiedName~FindingDecisionEditorTests|FullyQualifiedName~StageExecutionComponentTests' --logger 'console;verbosity=minimal'
```

Node was not installed on this session's PATH: the initial `node --test ...` attempt exited 127. The installed Bun runtime ran the existing Node-test imports successfully using its compatibility layer:

```bash
bun test ./tests/ReviewForge.Service.Tests/dashboard-commands.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-worklist.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-board.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-dialog.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-dialog-native.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-execution.test.mjs ./tests/ReviewForge.Service.Tests/dashboard-oat-commands.test.mjs
```

This focused JavaScript run passed. Bun's compatibility mechanism is documented in its implementation: <https://github.com/oven-sh/bun/blob/main/src/js/node/test.ts>. This is not a Node-runtime verification result.

An additional in-memory Bun dispatch probe against the real `dashboard-commands.js` confirmed:

```text
Ctrl/Cmd+K from a finding card -> commands dispatched
Ctrl/Cmd+K from an ordinary action button -> no dispatch
N/new review -> no dispatch
PageDown on a finding -> no dispatch
Home on a finding -> no dispatch
A while a dialog is open -> no dispatch
```

These are dispatcher observations, not live-browser interaction tests. No production service/browser was started and no Azure DevOps request was submitted.

## Decision for the refactoring plan

- Add a cost-estimation slice, including the missing safe usage/model aggregates, public catalog integration, rate provenance, explicit estimate/billing labels, and run/stage display.
- Add a keyboard-first slice: one discoverable command inventory, modal-aware command scopes, next/previous navigation, status actions, and keyboard-only draft/normal enqueue with explicit final confirmation.
- Preserve opt-in single-letter commands for accessibility; make them easy to discover and enable. The palette chord must work from common action/search contexts and an active findings dialog, without leaking commands into background panes or stealing ordinary typing/IME keys.
- Add integration regressions joining realistic focus/event targets to actual command execution, and execute the `.mjs` suites in CI. Complete a trusted-HTTPS real-browser pass before claiming the entire keyboard workflow works.

Remaining gaps: no full suite/coverage run, no Node runtime run, no real-browser/assistive-technology verification, no live submission/publication, and no provider invoice reconciliation. Pricing catalog availability was verified; accuracy/completeness for every configured model, tier, cache mode, or subscription was not.

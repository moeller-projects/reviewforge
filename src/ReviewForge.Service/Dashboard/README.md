# Browser dashboard hosting

## Login and session

Open `https://<service>/`: it redirects to `/dashboard`. Without a valid session, dashboard
page navigation redirects to `/dashboard/login`. Submit an existing environment-configured
API key to continue to `/dashboard`. API and circuit auth failures remain 401. The login form
is a regular server POST, not an interactive component: the key never enters component
state, hydration, a URL, browser storage, or the HTTP adapter. Failed credentials produce
a generic response. Login POSTs have a five-attempt/minute/IP fixed-window budget.

The `__Host-ReviewForge` cookie is HttpOnly, Secure, SameSite=Strict, path `/`, with no
Domain or persistent expiry. Sessions expire eight hours after login, never slide, and
contain only a random session ID and a generic identity. Closing the browser is not a
server-side revocation mechanism; use the antiforgery-protected logout form. Logout
revokes the session ID immediately, including replayed cookies. The session registry is
process-local and bounded at 10,000 live sessions; capacity exhaustion returns 503.

Cookie validation and the session registry protect every HTTP read/action. The interactive
server hub requires authorization for page, negotiate, and reconnect and uses .NET 11
`ConfigureConnection.CloseOnAuthenticationExpiration=true`. The circuit authentication
provider revalidates every 30 seconds for logout/expiry; the HTTP action boundary refuses
revoked/expired sessions immediately, even before the UI notices.

## Component HTTP boundary

Inject scoped `DashboardBrowserClient`, not `DashboardQueryService`, `RunSubmissionService`,
or queue services. It provides:

- `GetDashboardAsync` for PR selection and `GetRunWorklistAsync` for bounded global history.
- `GetDraftCapabilityAsync` and `SubmitDraftAsync` for the default read-only workflow.
- `GetRunStatusAsync` / `GetRunDetailsAsync` for run inspection.
- `SetFindingDecisionAsync` / `SetBatchFindingDecisionsAsync` for versioned individual/batch
  human decisions and `GetFindingDecisionHistoryAsync`
  for one finding's bounded history on demand.
- `PublishSelectedDraftAsync` for an explicit, nonempty snapshot of all eligible approved findings
  in the run, independent of filters, and `ReconcileDraftAsync` for read-and-audit recovery that never posts to the PR.
- `CompareDraftAsync` to refresh discussion comparison for eligible unpublished draft findings without
  approving or posting; unknown publication intents are excluded.
- `SubmitReviewAsync` for first-class Normal review (`ForceReview=false`) and separately confirmed forced reruns.

All calls return typed `BrowserResult<T>` and accept cancellation. Run/finding wire DTOs
are explicit safe projections, not persistence entities or raw exception payloads.

`BrowserOutcome` distinguishes success/accepted, invalid input, unauthenticated/forbidden,
conflict, not found, rate limiting, unavailable queue/service, network failure, and cancellation.
The adapter imports `dashboard-http.js`, strictly allowlists methods/routes/query parameters,
sends same-origin session credentials, obtains a fresh CSRF token from protected
`GET /dashboard/session` for each POST, and aborts fetch on cancellation. It never receives
or resends an API key. Only typed safe decision/publication error results reach components;
arbitrary server error bodies do not. Do not call JS interop during prerender.

JSON responses above 16 KiB cross Interactive Server interop through an `IJSStreamReference`,
not a single SignalR completion. The browser client reads at most 8 MiB, disposes the stream
and reference, and maps unreadable/oversized streams to a safe transport error. Keep the
SignalR message limit unchanged; raising it globally is not the large-findings transport.

The inventory, history, draft capability/submission, run status/details, decisions, comparison and
selected-publication endpoints opt into `DashboardSessionAccess` metadata. Cookie POSTs
validate antiforgery at the API-key filter before any mutation.
An explicitly presented header key must itself be valid; a cookie cannot rescue a bad key.
All existing endpoint rate limits, validation, claims, queue capacity and ForceReview
semantics remain in force. Header-key clients need no CSRF token. Discovery, resolutions
and MCP remain header-key-only (MCP's existing query-key mode is unchanged). API auth
failures remain JSON/status errors, never HTML login redirects.

`/dashboard` groups runs by full PR identity, observed head chronology and run chronology;
`/dashboard/start` owns submission separately from worklist polling. Run detail links use
`/dashboard/runs/{runId}`. Missing open-inventory entries use the bounded per-PR metadata cache
and `IPullRequestSource.GetPullRequestMetadataAsync`; only authoritative completed/abandoned
states suppress attention. Unknown/inaccessible PRs remain unknown, and all durable history stays
navigable. Lifecycle/head filtering precedes response pagination; metadata failures produce safe
warnings while durable-store failures still fail the read. The new lookup is list enrichment, not
publication authorization or a review-engine fallback. Human decisions, lightweight verification
and publication state are separate concepts. See [technician workflow](../../../docs/dashboard.md#start-inspect-and-decide).

Framework, theme, dialog and adapter assets are public, manifest-listed, and contain no secrets
or personalized data. Personalized responses retain no-store and nosniff headers. The
static-asset development catch-all is disabled to preserve unknown API route semantics.

## Workbench state and commands

Board is the only findings layout. `FindingWorkspaceState` owns filters, focus and unsaved edits,
not user-managed selection. Details load in a native modal; its frozen matching order supports
Previous/Next and confirmed-save advancement. Board drag and native Move to affect one card;
rejection opens a reason editor and never publishes. Only confirmed authoritative saves change
placement. Decisions remain restricted to successful completed drafts.

Bulk approval/rejection snapshots matching eligible Pending IDs/versions, previews exclusions and
applies the 500-item limit without truncation. Rejection supports shared reasons and per-item
overrides. HTTP 200 can contain partial outcomes: consume `errorCode` and every item. Conflicts,
unknown and unattempted items remain visible. Never retry a mutation automatically. Publication
uses a separately confirmed, run-wide approved snapshot with exclusions/head/versions. Unknown
publication needs explicit read-and-audit reconciliation, never reposting.

`dashboard-commands.js` owns scoped keyboard listeners. Findings use Up/Down, Home/End, Enter,
Escape, `/` and Ctrl/Cmd+K; J/K, A/R/D, N and ? are opt-in. Worklist controls use Up/Down,
Home/End and Left/Right expansion with native activation. Typing, composition, repeats, unrelated
native controls and dialogs keep their keys, except the explicit palette shortcut. The innermost
active scope owns each command. The palette supports search, Up/Down result focus, Home/End
on results and native button activation. `RunCommandPicker` reads bounded attention/recent
snapshots through the browser adapter only after interactive render, cancels reads on disposal,
and delegates run navigation to the owning scope so unsaved-reason/save guards remain authoritative.
`DashboardPresentation.RunUrl` keeps palette and worklist destinations aligned. Panel run search
is independent of the loaded worklist view and makes no per-keystroke requests.
Listeners and late callbacks retire on disposal/hidden-section transitions. Returning from the
palette restores details-heading or board-card focus. The stage inspector has its own focus scope.

Advance after a confirmed individual save and successful refresh defaults on; stay is optional.
The frozen matching order is not silently broadened on completion. Bulk actions never advance.
Theme, shortcut/advance choices, the selected price model and cached public rates are browser
preferences. Finding payloads, drafts, reasons and run estimates stay out of storage.
Run sections retain mounted findings/execution state in circuit memory; leaving the run retires it.
Worklist search/expansion/window/scroll survive return within the circuit, not a new circuit.
Dashboard search covers loaded history.

## Execution inspection

The run's Execution section shows only recorded stage evidence, with timeline and duration-table
views and a shared stage inspector. The waterfall stays chronological; sort the table by measured
duration to find bottlenecks. Missing timings remain unavailable; queue wait is separate from execution.
Planned stages and live current-stage status do not prove historical execution. Terminal
interrupted records remain partial; detailed model/tool-call data is not inferred.

Select a stage button with Up/Down or Home/End, or use the previous/next failed-stage controls
(which wrap chronologically). The inspector exposes safe outcome/failure codes and timestamps.
Explicit Copy run ID / Copy trace ID buttons announce success or offer manual copy if browser
clipboard access fails. This surface never includes raw run errors or configuration.

The dashboard records no agent conversation transcripts in the database; opt-in traces remain private files.
`StageAgentTraceDialog`, keyed by run and stage, places **View agent trace** beside the inspector's
technical details for the four agent stages. It uses `WorkbenchDialog` and mounts `StageAgentTraceView`
only while open. Close/Escape dispose the viewer; focus returns to the trigger when present. The dialog
opts out of parent live announcements; only its short load status is live.

`dashboard-agent-trace.js` requests `/reviews/{runId}/agent-trace/{stage}` on open and **Refresh trace**,
with same-origin credentials, no-store caching, bounded streamed reads and no background polling.
Only run/kind/stage identifiers enter interop. `FileAgentTraceWriter.ReadLatestAsync` shares the
writer's private-root/link guards and gate, searches one generated run directory, validates the
sanitized export schema/correlation, and returns a typed projection, never raw JSON or host paths.
See [API bounds and states](../../../docs/api.md#agent-trace-reads). Run details and durable diagnostics
remain unchanged. Collection-disabled mode performs no directory reads.

Messages form one chronological reading column. Outcome/profile/count stay visible; **Pass details**
contains identifiers/times and **About this trace** holds capture limitations. Tool payloads and
provider-exposed reasoning summaries use native disclosures and the existing code panels. Theme
and typography come from the dashboard tokens. Content uses `textContent`, never HTML/Markdown
evaluation. Trace content crosses only the authenticated HTTP read, not JS interop, circuit state,
application logs or browser storage. Disposal aborts reads, rejects stale responses and clears the
owned DOM. No folder handles, file pickers, trace cache or transcript database are added.
Exports remain sensitive and are not completion or replay evidence.

Stage inspectors show provider-reported input/output/total tokens; missing usage is unavailable,
not zero. The page-only cost calculator applies input/output USD-per-million rates to recorded usage.
`TokenPricePicker` loads bounded OpenAI text prices from models.dev on request and remembers the
selected model/catalog per browser through `dashboard-prices.js`; manual edits clear the remembered
model. No prices/amounts are saved with runs. One rate pair applies to all stages without model/cache/tier
adjustments: approximate API-equivalent value, not a bill.
No worker, agent, adapter, diagnostic-schema or persistence change is required. Detailed model-call
metadata remains readable only for historical runs.

`ReviewWorker` acknowledges reclaimed executions using an independent completion marker and a
terminal durable run, independent of any diagnostic payload. Legacy finalized profile markers
remain recognized. Failed preflight preserves records and leaves the queue row reclaimable;
it must not journal a new failure over completed history. Diagnostic history is not a checkpoint.
See the [legacy profiling reference](../../../docs/model-profiling.md) for historical metadata.

## Oat dependency and UI ownership

Both the shell and login use the matched, unmodified `@knadh/oat@1.1.0` assets under
`wwwroot/vendor/oat/1.1.0/`, including the MIT license and package/file provenance.
`dashboard-theme.js` remains the only pre-paint preference controller. CSS order is Oat,
`dashboard-oat-theme.css` (brand, semantic tokens and compact density), then `dashboard.css`
(product geometry, states and accessibility). Oat's layered rules do not override unlayered
custom declarations just because a stylesheet is loaded later: delete redundant primitives.
Load the full JS bundle only once per document, not on every enhanced navigation.

Oat's global tooltip handler mutates attributes and inserts siblings. Do not add `title` or
`data-tooltip` to ordinary Blazor-rendered nodes; keep exact identifiers, timestamps and
blocked-action reasons visible/accessibly described. Any future tooltip island needs an
explicit JS-owned subtree, update/disposal contract and browser proof. Dialog interop scopes
an exact-target touch boundary to owned dialogs because Oat otherwise closes them on padding
or backdrop touch without consulting cancellation gates. Never wire an unguarded native
close to a dirty rejection or publication/approval confirmation. Read-only keyboard-help dialogs
use native/Oat `commandfor` closure; their close observer synchronizes Blazor once and restores
the same modal if the circuit cannot acknowledge dismissal, allowing explicit retry after
reconnect without reopening retired components.

Keep route keyboard/IME guards, modal continuity, board domain moves, execution
navigation, HTTP/authentication/CSRF and immutable publication decisions product-owned.
Upstream tabs, dropdowns, upload and tag-input widgets are not substitutes for those contracts;
do not introduce features solely to consume the dependency. Remaining product styles own
board/modal geometry, evidence/code overflow, execution density, semantic
review states, responsive switching and accessibility helpers.

For an update: choose an explicit release, download its exact npm tarball without executing
scripts, verify registry integrity and both asset hashes, retain the full license, and update
provenance. Audit changed semantic selectors, global handlers and custom-element lifecycle
before replacing the matched pair. Run .NET coverage and dashboard Bun tests, verify publish
assets, and separately validate real HTTPS rendering, keyboard, touch, focus and navigation.
The source-derived compatibility proposal is Chromium/Edge 123+, Firefox 129+, Safari/iOS 18+;
this is not rendered certification or a substitute for currently security-supported browsers.
Real-browser review remains a release gate until explicitly performed.

## Deployment requirements

- **HTTPS is required as observed by ASP.NET Core.** The secure cookie policy is not
  weakened in development or tests. Login over HTTP returns 400. Use HTTPS at Kestrel,
  including a trusted TLS upstream hop if a proxy is present. Compose serves HTTPS on
  port 9090 and requires read-only PFX/public-CA mounts plus an environment-supplied password;
  see [certificate setup](../../../docs/dashboard.md#docker-certificates).
- This host does **not** enable forwarded-header processing or trust arbitrary
  `X-Forwarded-Proto`/`X-Forwarded-For` values. TLS termination with plain HTTP to Kestrel
  therefore does not enable login. A future deployment change must explicitly configure
  trusted proxy/network addresses before enabling forwarded headers; never trust all
  peers. Login rate limiting currently sees the connection peer IP, so a proxy shares
  its login budget across clients.
- Data Protection deliberately uses an **ephemeral provider**. It writes no keys into
  the read-only container home/rootfs. Restart invalidates cookies, antiforgery tokens,
  pending interactive reconnects, and the process-local session registry. Users must
  reload the login form and log in again. This is an intentional single-instance design,
  not durable or multi-replica session support. No persistent key mount is required.
- Keep request-body logging disabled for login. Do not add API-key claims, credential
  echoes, query-key login, insecure-cookie fallbacks, browser storage, or a direct DI
  shortcut around the HTTP API boundary.

The shell uses native controls and purpose-built Blazor components on self-hosted Oat
1.1.0 CSS and JavaScript, without an npm runtime package or remote font dependency. Theme defaults to the OS and follows OS changes;
choosing Light or Dark applies immediately and stores only `reviewforge.theme` in local
storage. Choosing System removes that override. If storage is denied or invalid, the
page uses the system preference. Login shares these controls and visual tokens without
changing its POST/CSRF flow. Confirmations use native modal dialogs: cancellation never
submits, and dialog interop restores focus when its trigger still exists.

Verification: .NET service tests exercise real HTTPS host requests and bUnit exercises
native shell/interop outcomes. `bun test ./tests/ReviewForge.Service.Tests/dashboard-*.test.mjs`
checks the fetch module's allowlist, credentials, CSRF and abort behavior, theme preference
resolution, and dialog listener/focus lifecycle without credentials or a browser.
Automated DOM tests do not establish real-browser focus trapping, background inertness,
first-paint flash, contrast, or responsive layout; those checks remain release gates.
See the [dashboard guide](../../../docs/dashboard.md), including its open verification items.
Real proxy/browser/WebSocket deployment smoke testing remains a deployment-owner responsibility;
no external credential is needed for the fake-host tests.

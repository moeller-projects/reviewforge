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
- `GetRunStatusAsync` / `GetRunDetailsAsync` for run inspection and `GetTranscriptAsync` for
  explicit terminal-only session-content pages. JSON download uses a native authenticated anchor.
- `SetFindingDecisionAsync` / `SetBatchFindingDecisionsAsync` for versioned individual/batch
  human decisions and `GetFindingDecisionHistoryAsync`
  for one finding's bounded history on demand.
- `PublishSelectedDraftAsync` for explicit, nonempty approved selections and `ReconcileDraftAsync`
  for read-and-audit recovery that never posts to the PR.
- `SubmitReviewAsync` for the confirmed advanced ordinary-review action.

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

The inventory, history, draft capability/submission, run status/details, decisions and
selected-publication endpoints opt into `DashboardSessionAccess` metadata. Cookie POSTs
validate antiforgery at the API-key filter before any mutation.
An explicitly presented header key must itself be valid; a cookie cannot rescue a bad key.
All existing endpoint rate limits, validation, claims, queue capacity and ForceReview
semantics remain in force. Header-key clients need no CSRF token. Discovery, resolutions
and MCP remain header-key-only (MCP's existing query-key mode is unchanged). API auth
failures remain JSON/status errors, never HTML login redirects.

`/dashboard` groups runs by full PR identity, observed head chronology and run chronology;
`/dashboard/start` owns submission separately from worklist polling. Run detail links use
`/dashboard/runs/{runId}`. Human decisions, lightweight verification and publication state
are separate concepts. See [technician workflow](../../../docs/dashboard.md#start-inspect-and-decide).

Framework, theme, dialog and adapter assets are public, manifest-listed, and contain no secrets
or personalized data. Personalized responses retain no-store and nosniff headers. The
static-asset development catch-all is disabled to preserve unknown API route semantics.

## Workbench state and commands

Queue is the default; Board reuses the same `FindingWorkspaceState`, inspector and command guards.
Selection is independent of technical publication eligibility, survives filtering and reports hidden
items. Select-all-matching covers only loaded findings. Board drag and native Move to affect one
card; rejection opens the reason composer and never publishes. Only confirmed authoritative saves
change placement. Decisions remain restricted to successful completed drafts.

The shared rejection composer snapshots selected IDs/versions, previews shared reasons with
per-item overrides, validates effective reasons and submits one batch under one PR claim. HTTP 200
can contain partial outcomes: consume `errorCode` and every item. Only confirmed saves leave
selection; conflicts, unknown and unattempted items remain. No automatic mutation retry/replay.
Publication is separately prepared from explicit selection with readable exclusions/head/versions,
then confirmed. Unknown publication needs explicit read-and-audit reconciliation, never reposting.

`dashboard-commands.js` owns route-root keyboard listeners. Findings use Up/Down, Enter, Space,
Shift+Up/Down, Escape, `/` and Ctrl/Cmd+K; J/K, A/R/D and ? are opt-in. Worklist controls use
Up/Down, Home/End and Left/Right expansion with native activation. Typing, composition, unrelated
native controls and open dialogs keep their keys. Command availability is shared with buttons;
listeners and late callbacks are retired on disposal/hidden-section transitions. The transcript uses
native controls; the stage inspector has its own focus scope, not global finding shortcuts.

Advance after a confirmed individual save and successful refresh defaults on; stay is optional.
The deterministic filtered pending order is not silently broadened on completion. Bulk actions
never advance. Theme, queue width and shortcut/advance choices are the only persistent browser
preferences. Finding payloads, drafts, reasons, selections and transcript content stay out of storage.
Run sections retain mounted findings/execution state in circuit memory; leaving the run retires it.
Worklist search/expansion/window/scroll survive return within the circuit, not a new circuit.
Dashboard search covers loaded history; transcript stage filtering covers only its current page.

## Execution inspection

The run's Execution section shows only recorded stage evidence, with timeline and duration-table
views and a shared stage inspector. Order stages chronologically or by measured duration to
find bottlenecks. Missing timings remain unavailable; queue wait is separate from execution.
Planned stages and live current-stage status do not prove historical execution. Terminal
interrupted records remain partial; detailed model/tool-call data is not inferred.

Select a stage button with Up/Down or Home/End, or use the previous/next failed-stage controls
(which wrap chronologically). The inspector exposes safe outcome/failure codes and timestamps.
Explicit Copy run ID / Copy trace ID buttons announce success or offer manual copy if browser
clipboard access fails. This surface never includes raw run errors or configuration.

### Post-run session transcripts

The run-detail transcript panel loads content only after termination. Separate sessions group main
review, author fix, Resolve triage, bounded edit passes and read-only finding verification.
New verification sessions use framework history, including tool calls/results and optional
JSON-format repair within the same session. Historical tool-free verifier attempts retain
`direct-chat-exchange` labels and may have separate malformed-response retry sessions.
The panel shows typed conversation text, tool requests/results and optional provider-exposed
reasoning, not private chain of thought or physical request profiling.
Paging replaces rows and stage selection only filters loaded content. Chat-option system
instructions remain excluded. Stage inspectors and transcript sessions show input/output/total
tokens; session usage covers the whole attempt rather than the loaded page. Partial, truncated, disabled,
expired, empty and legacy states remain explicit. Stored text is untrusted and never rendered as HTML.

`ISessionTranscriptStore` separates source-bearing content from legacy metadata. Capture is on by
default (`SessionTranscripts:Enabled=true`), with seven-day default retention and shared byte/row
limits. Set it to false where retaining source-bearing content is not authorized. Known credentials
are redacted; raw SDK bags, protected reasoning and arbitrary exceptions are excluded. Redaction does
not guarantee arbitrary source text is secret-free. Deployment controls must protect the SQLite
volume and backups. Do not put transcripts in browser storage or logs.

`ReviewWorker` acknowledges reclaimed executions using an independent completion marker and a
terminal durable run, even when content capture is disabled or expired. Legacy finalized profile
markers remain recognized. Failed preflight preserves records and leaves the queue row reclaimable;
it must not journal a new failure over completed history. Diagnostic history is not a checkpoint.
See [transcript reference](../../../docs/session-transcripts.md) for capture/access/retention and
[legacy profiling reference](../../../docs/model-profiling.md) for historical metadata.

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

Keep route keyboard/IME guards, queue resizing/continuity, board domain moves, execution
navigation, HTTP/authentication/CSRF and immutable publication decisions product-owned.
Upstream tabs, dropdowns, upload and tag-input widgets are not substitutes for those contracts;
do not introduce features solely to consume the dependency. Remaining product styles own
queue/board/inspector geometry, evidence/code overflow, execution/transcript density, semantic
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
See `PRODUCT.md`, `DESIGN.md` and `.impeccable/surfaces/dashboard.md` at the repository root. Real proxy/browser/WebSocket deployment smoke testing remains
a deployment-owner responsibility; no external credential is needed for the fake-host tests.

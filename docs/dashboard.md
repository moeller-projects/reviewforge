# Technician review dashboard

The technician dashboard is part of the Service host, not the Aspire telemetry dashboard.
Use it to start read-only review drafts, inspect runs, record finding decisions, and explicitly
post selected approved findings. Opening or refreshing it never enqueues reviews.
The advanced ordinary-review action can publish automatically; it is not the default.

## Discovery recovery results

Discovery has two independent outcomes. `POST /reviews/discover` reports new-review
`enqueued` / `skipped` results and a separate `recoveries` list for previously pushed fixes.
A draft or bot-authored head can skip a new review while recovery posts its missing announcement.
Recovery never runs reasoning, edits files, commits or retries a push; claim and head checks remain.

Recovery entries report `completed`, `unresolved`, `busy` or `failed`, with confirmed-intent,
posted-announcement, already-observed-announcement and unresolved counts. Announcement counts
include thread replies and fallback general comments. Partial success remains visible when a
later operation fails; an unknown outcome is not permission to repeat a host write blindly.

The dashboard shows totals and up to ten recovery rows from the latest completed sweep,
separately from new-review outcomes. This process-local snapshot has a completion time, is
unavailable after restart until a sweep finishes, and is not durable review history. Dashboard
reads never run discovery or post comments. Discovery submission remains API-key-only.

## HTTPS and deployment

Service, CLI, browser pages and MCP share **`https://localhost:9090`** by default:
`/` redirects to `/dashboard`, unauthenticated dashboard navigation redirects to
`/dashboard/login`, REST lives at `/reviews`, and MCP lives at `/mcp`. API and circuit
auth failures remain 401, not HTML redirects. Aspire exposes the same HTTPS port directly,
so do not run standalone and Aspire-hosted Service instances simultaneously.

Dashboard login requires HTTPS **as seen by Kestrel**. HTTP login returns 400 and
cookies are always Secure. There is no HTTP cookie fallback or automatic HTTP listener.

For local development, configure credentials as described in the [README](../README.md#run-it),
then provision and trust the development certificate and start the Service:

```bash
dotnet dev-certs https --trust
dotnet run --project src/ReviewForge.Service
```

Visit `https://localhost:9090/`. Bindings remain configurable with `--urls` or the
unprefixed `Urls` environment variable. The container uses `Urls=https://+:9090` to
listen on all container interfaces; Compose publishes it on host loopback by default.
Local `config.Production.toml` overrides must not reintroduce an old HTTP/second-port
binding. The checked-in default is HTTPS in every environment.

A browser trusting the development certificate does not necessarily make Node/Bun MCP
clients trust it. Export **only its public certificate** and launch the client with
`NODE_EXTRA_CA_CERTS` pointing to that PEM file; restart the whole client after setting
the variable. For example, in PowerShell (with the existing `.omp` directory):

```powershell
$cert = "$env:USERPROFILE\.omp\reviewforge-dev-cert.pem"
dotnet dev-certs https --export-path $cert --format PEM
$env:NODE_EXTRA_CA_CERTS = $cert
omp
```

Use `https://localhost:9090/mcp`. Do not disable TLS verification. If Kestrel uses a
custom certificate, trust its actual issuing CA instead of exporting a development
certificate. These setup commands are not evidence of a completed browser/MCP smoke test.

### Docker certificates

Compose maps host 9090 to container HTTPS port 9090. Before starting it, provision:

- `REVIEWFORGE_TLS_CERT_PATH`: absolute host path to a password-protected PFX containing
  the server private key, certificate and intermediate chain.
- `REVIEWFORGE_TLS_CA_PATH`: absolute host path to the public CA PEM used to verify the
  server certificate. For a self-signed development certificate this is its public PEM.
- `REVIEWFORGE_TLS_CERT_PASSWORD`: the PFX password, supplied through the environment only.

Keep TLS material outside the repository. Mounts are read-only at `/https/reviewforge.pfx`
and `/https/ca.pem`; missing host files fail instead of becoming directories. On Linux,
ensure the container's uid 1654 can read both files while restricting private-key access
(for example owner 1654 and mode 600 for the PFX). The image uses curl for an HTTPS
`/health` check with `--cacert /https/ca.pem`; it validates the chain and localhost hostname.
The server certificate must therefore cover `localhost`, plus any other hostname used by
clients. For a different deployment hostname/topology, explicitly adjust both the health
check and certificate rather than bypass validation.

For local Compose development only, the same .NET development certificate can be exported
outside the repository (set a nonempty password securely in the environment first):

```bash
mkdir -p "$HOME/.reviewforge/tls"
dotnet dev-certs https --export-path "$HOME/.reviewforge/tls/reviewforge.pfx" --password "$REVIEWFORGE_TLS_CERT_PASSWORD"
dotnet dev-certs https --export-path "$HOME/.reviewforge/tls/ca.pem" --format PEM
export REVIEWFORGE_TLS_CERT_PATH="$HOME/.reviewforge/tls/reviewforge.pfx"
export REVIEWFORGE_TLS_CA_PATH="$HOME/.reviewforge/tls/ca.pem"
# Apply restrictive permissions/read access for uid 1654 before starting Compose.
docker compose up --build
```

For production, use operator-provisioned certificates and direct HTTPS to Kestrel or TLS
pass-through. Kestrel settings can be supplied through environment variables such as
`Kestrel__Endpoints__Https__Url` and `Kestrel__Endpoints__Https__Certificate__Path`;
keep certificate passwords in the environment only. Preserve the read-only root filesystem,
non-root user, loopback default and existing hardening. `.env*`, local `config.*.toml`
and certificate/key files are excluded from the Docker build context. No writable Data
Protection key mount is required. Docker/Aspire TLS startup, browser/WebSocket behavior
and end-to-end MCP trust require deployment-owner validation.

**TLS termination at a proxy followed by HTTP to this host is not a supported dashboard
setup as shipped.** The host does not configure trusted forwarded-header processing.
A browser-facing HTTPS URL alone does not make `Request.IsHttps` true. Do not trust
arbitrary `X-Forwarded-*` headers or weaken Secure cookies to work around this. A future
proxy deployment must explicitly restrict trusted proxies/networks, validate scheme and
client-IP handling, and test authentication, antiforgery, WebSocket upgrade/reconnection,
and rate limits before exposure. Without client-IP forwarding, proxy clients share the
proxy's rate-limit partition.

Use **one Service instance**. Sessions and PR claims are process-local; sharing only a
SQLite database or adding load-balancer affinity does not provide a supported multi-instance
security/concurrency model. Data Protection uses ephemeral process-local keys. Restarting
the service intentionally invalidates all dashboard sessions; persistent key storage alone
would not preserve the process-local session registry.

## Login and session security

1. Open `GET /dashboard/login` over HTTPS and enter an existing API key configured through
   `REVIEWFORGE_API_KEYS`. Login is an antiforgery-protected form POST, limited to five
   attempts per minute per remote IP. Invalid credentials return 401; HTTP or invalid
   antiforgery input returns 400; session-capacity exhaustion returns 503.
2. Successful login redirects to `/dashboard`. The nonpersistent, HttpOnly
   `__Host-ReviewForge` cookie has Secure and SameSite=Strict protection and a **fixed
   eight-hour maximum**, with no sliding renewal. Browser session closure can end it earlier.
3. Use Log out to POST `/dashboard/logout` with antiforgery protection. Logout revokes
   the server session and clears the cookie. GET is not a logout operation.

The submitted API key is not retained in session claims, browser storage, rendered page
state, or application logs. Do not enable request-body logging on the login route. API
keys are shared credentials, not individual user identities or per-project authorization.
Removing a configured key is not a revocation mechanism for already-issued sessions;
logout, expiry, or service restart ends those sessions.

The page, initial rendering, and interactive-server endpoints require authentication.
Each dashboard HTTP read/action validates its session. Circuit identity revalidation runs
every 30 seconds, and connections are configured to close at authentication expiration.
Expiry must stop reads and reruns, not merely hide controls. Actual deployed browser and
WebSocket expiry/reconnection checks are still required before release.

## API and antiforgery reference

Existing `X-Api-Key` clients keep their authentication behavior. A valid dashboard cookie
is an alternative **only** for these API endpoints:

| Endpoint | Contract |
|---|---|
| `GET /reviews/dashboard` | PR inventory and advisory operational state for PR selection. |
| `GET /reviews/history` | Bounded run worklist; `offset`, `count`, `attentionOnly`, and optional complete PR scope. |
| `GET /reviews/drafts/capability` | Whether strict finding verification permits draft reviews. |
| `POST /reviews/drafts` | Submit an explicitly requested read-only draft. |
| `GET /reviews/{runId}` | Safe status read-through from tracker, queue, then durable run. |
| `GET /reviews/{runId}/details` | Finding payloads, verification evidence, human decisions, and publication audit. |
| `GET /reviews/{runId}/model-calls?after=0&count=50` | Terminal-only metadata pages; active, legacy, expired, truncated, incomplete and observed-empty states are explicit. |
| `POST /reviews/{runId}/decisions` | Save a revision-scoped decision using its expected version. |
| `POST /reviews/{runId}/decisions/batch` | Save 1–500 explicit unique findings with per-item versions and outcomes under one PR claim. |
| `GET /reviews/{runId}/decisions/history?findingId=…` | Latest 100 immutable decisions for one run-local finding, loaded on demand. |
| `POST /reviews/{runId}/publish` | Explicit nonempty selected approved findings and expected approval versions. |
| `POST /reviews/{runId}/reconcile` | Explicitly inspect existing threads and repair publication audit; never posts findings. |
| `POST /reviews` | Advanced ordinary review, which may publish and apply configured authorized fixes. |

Reads use the status rate-limit policy; submissions, decisions, and publication use the submission policy.
Every cookie-authenticated POST also requires a valid antiforgery token.

The same-origin browser adapter obtains a request token from authenticated
`GET /dashboard/session` and sends `X-CSRF-TOKEN` for each mutation. Login and logout use
antiforgery form tokens. The session does not grant access to `POST /reviews/discover`,
`/resolutions`, or `/mcp`. MCP's existing query-key alternative
is not accepted for dashboard login. An explicitly supplied invalid API-key header is
not rescued by a valid cookie. API failures return HTTP status codes, not HTML redirects.

Example ordinary submission body (no browser-supplied head SHA is trusted):

```json
{
  "org": "my-org",
  "project": "my-project",
  "repositoryId": "my-repository-id",
  "prId": 1234,
  "forceReview": true
}
```

`forceReview` is optional and defaults to `false`. True bypasses **only** same-head
suppression for a manual ordinary review. Draft checks, shared PR claims, author/fix
permissions, head pinning, and push safeguards remain. It is rejected for other run kinds
or nonmanual submission. The advanced ordinary-review action sets it after confirmation.
Explicit manual read-only ReviewDraft runs independently allow draft PRs and already-reviewed
heads without `forceReview`; this does not change ordinary automatic-review or Resolve gates.
Draft reviews require `VerifyFindings:Enabled=true`.

Submission responses remain: 202 `{runId, statusUrl}`, 400 invalid request/antiforgery,
401 missing or invalid authentication, 409 another run owns the PR (conflicting `runId`
when available), 429 rate limited, and 503 queue full/unavailable. An accepted run can
subsequently skip, including when the PR is a draft. Rerun availability is advisory;
the submission-time claim check is authoritative under races.

The opt-in OpenAPI endpoint described in the [README](../README.md#configuration) includes
the optional submission flag and dashboard response schema; this reference additionally
documents the browser cookie/antiforgery boundary.

## Start, inspect, and decide

1. Choose **Start draft review** to open `/dashboard/start`. Search the retrieved PRs,
   including draft PRs and already-reviewed heads. An active PR claim prevents a second run.
2. Select a PR to start a read-only draft. Verification must be enabled. Accepted submission
   opens `/dashboard/runs/{runId}`; it does not mean analysis has completed.
3. Inspect **Findings**, with **Execution** and **Context** available for investigation.
   Compare candidate evidence with the independent verification, human-decision and publication states.
4. Use the finding's decision footer: **Approve**, **Reject**, or **More → Defer**. Use **More → Edit decision / reason**
   to edit an optional reason. Reject opens the required reason form. Approval does not post;
   rejection is internal and never closes a thread or posts a rebuttal. Decisions are scoped to
   this run's reviewed revision and do not silently suppress findings on later revisions.
5. Select findings and choose **Review publication (N)** in the run header. Review the frozen preview's
   titles/locations, reviewed head, approval versions and per-finding exclusions before confirming.
   The server checks approval versions, the PR claim, and the current head again. If the head changed,
   start a new draft. Empty selection is never interpreted as publish all in the technician API.

### Duplicate findings

Finding evidence shows the latest PR-discussion comparison: **Duplicate**, **Uncertain** or **NoMatch**,
with matching thread IDs, a reason and check time. Clear duplicates receive no repeated finding comment or
automatic fix; uncertain matches retain normal eligibility. Comparison is independent of validation and approval.

Draft publication checks fresh discussions again before posting. Selecting and approving a finding requests
that check; it does not override a duplicate. A fresh check can clear suppression when the covering discussion
closes. Per-finding publication outcomes explicitly report `SuppressedDuplicate`.

On completed drafts, **Compare with current threads** refreshes eligible unpublished findings without
requiring approval or a publication selection. It saves comparison evidence only: no comments, decisions,
fixes or publication audit are written. It checks the reviewed head, shares the PR claim and uses the same
bounded comparison as publication. Published findings and unknown publication intents are excluded;
reconcile unknown outcomes first. The button does not override suppression, and publication still rechecks.

New information on a same-key ReviewForge-owned open thread appears as an update,
not `AlreadyPosted` merely because the older thread exists. Ambiguous writes remain unknown until their
actual bot comment is observed; an update does not increment the newly-created-thread count.

### Review workspace

The compact run header shows the PR, run kind/state, repository, reviewed head and update time.
Run details inherit the application background, accent and semantic success/warning/error colors; cards use
subtle gradients of the existing surface colors rather than a separate palette. Finding rows have a common
left edge after the checkbox gutter.
**Run info** exposes full identifiers, observed-head metadata and **Refresh** in a bounded panel. Source/head warnings share one
notice with expandable details; a changed head blocks posting, while an unknown head still requires the server check.
Human-decision counts are separate from run completion, and unavailable observation counts stay unavailable.

Search and the decision filter stay visible. **Filters** contains Pipeline, Publication, Severity and Order;
its count indicates non-default advanced filters even when the panel is closed. **View** contains Queue/Board
and queue-width preferences. Closing these controls does not clear filters or selection.

On wide screens, findings use a queue, evidence pane and status rail. The rail becomes a compact strip when
available inspector space is narrower, including with a wide saved queue preference. Phones show the list or
focused finding with **Return to findings**. The queue marks severity, focus and selection separately;
full locations remain accessible, and ambiguous shortened paths expand rather than identifying two files alike.

Snippets use a contrasting, scrollable code panel. The location header is the stored file anchor; gutter numbers
are explicitly snippet-relative and do not claim a file-line mapping. Suggestions retain their original text and
whitespace. Snippets and suggestions are encoded text, not evaluated HTML or Markdown. Verification evidence,
original/accepted payload details and provenance are expandable. Blocking validation/verification evidence opens
by default. **Decision history** loads only on request, inside the focused finding, not under a different finding.
The execution timeline aligns stage/outcome, elapsed-time interval, duration and token columns. Bars share
one scale: their position is the start offset and their length is the measured duration, not completion progress.
Missing/partial timing stays explicitly unavailable. The layout reflows when the stage pane is narrow, and
failed-stage navigation appears only when there are recorded failures.
Execution's stage inspector and transcript session usage show exact token counts as visible text, without
DOM-mutating tooltip enhancement; timeline and table totals retain compact units.

### Queue or decision board

Findings open in **Queue** by default. Choose **View → Board** to group the same filtered findings into
Pending, Approved, Deferred, and Rejected columns. Pipeline and publication state remain
separate labels. Both views share the evidence inspector, history, selection, filters and
unsaved reasons; switching views or run sections retains that context and run-local scroll.

Use a card's **Move to** select with keyboard, mouse or touch, or drag one card to a column.
A move always targets that card, not the selected group. Rejected opens the existing required-reason
composer for that one card; cancel writes nothing. Use the explicit selected actions for a batch.
On phones, **Show column on phone** switches columns without precision dragging.

Placement changes only after authoritative data confirms the versioned decision. During a save,
the original placement remains visible. Conflicts keep current placement and unsaved reasons;
review the current version before submitting again. Approval and dragging never publish comments,
and moving a posted finding never retracts its thread. Ordinary and resolve runs remain read-only.
Real-browser drag, focus, touch, reflow and assistive-technology validation remain release gates.

### Keyboard, preferences, and focus

In the findings queue or board, focus a row/card: Up/Down moves focus, Enter opens evidence,
Space toggles selection, and Shift+Up/Down extends a range. Escape returns from evidence
before clearing selection; it does not discard reason drafts. `/` focuses loaded-finding search.
Use the **?** control (Commands and keyboard help) or Ctrl/Cmd+K for the scoped command dialog and ordinary
button alternatives. Commands do not capture typing, IME composition, inputs, textareas,
selects, contenteditable, unrelated native controls, or an open dialog.

Single-letter shortcuts are **off by default**. Enable them in the command dialog for J/K
navigation, A approve, R reject, D defer, and ? help. **Advance to next pending after a
confirmed individual save** is on by default; turn it off to stay. Advancement waits for a
confirmed save and successful authoritative refresh, follows the current filtered order,
and announces completion without changing filters. Bulk saves never advance through items.

Color theme defaults to System, with immediate Light/Dark overrides. Browser storage contains
only theme, shortcut/advance preferences and queue width (25–65%, under **View**), not findings, selections,
reasons, profiling payloads or credentials. Run-local drafts, focus, selection and scroll stay
in circuit memory across reads and run-section/view changes, not durable cross-device storage.
On phones, inspect a finding then use **Return to findings**; Board also offers a column picker
and **Move to** instead of precision dragging. Real-browser focus and touch checks remain open.

### Selected decisions

Select findings with their checkboxes, a Shift range, or **Select all matching**. Selection
includes loaded findings hidden by subsequent filters. The contextual bulk bar appears only with selection and
reports the hidden count. **Approve selected**, **More → Defer selected**, and **More → Reset selected to pending** save internal
decisions for the entire selection, not just visible rows. Review unsaved individual drafts
first. Bulk actions never advance the focused finding or post external comments.

The batch request contains `headSha` and a nonempty `selections` array (maximum 500).
Each selection contains `findingId`, `expectedVersion`, `state`, and `reason`. IDs must be
unique and belong to the run. Only successful completed draft runs are editable. The API
also accepts rejection when every rejected item supplies its own nonblank effective reason;
the dashboard's shared/override rejection composer pins those reasons and versions before submission.

Choose **Reject selected with reasons** to preview the pinned titles/locations and effective
reason for each finding. A nonblank override wins over the shared reason; clearing the override
restores the shared reason. Every effective reason must contain 1–2,000 characters after trimming.
The confirmation freezes identities, expected versions and reasons; later selection changes cannot
add items to that request. Cancel or leaving the run warns before discarding edited reasons.
Confirmed saves leave the composer; unresolved items keep their reasons and original versions.
Review current decisions, explicitly discard the unresolved draft, and compose a new batch to retry.

Read `errorCode` and every entry in `items`, even with HTTP 200: operational failures can
return a structured partial response. `Saved` confirms a new immutable version; `Conflict`
means the version was stale; `Invalid` means the member/state/version/reason was invalid;
`NotAttempted` means no append was started; `Unknown` means an append might have saved.
Envelope, authentication, eligibility and reviewed-head failures write nothing. A stale item
or invalid reason does not block valid peers. Claim loss, cancellation or storage failure
stops further processing. No automatic retry occurs. The UI removes only confirmed saves
from selection and retains unresolved items, including hidden ones. After an unconfirmed
transport outcome, refresh authoritative data and inspect decisions before another save.

A human approval cannot override failed anchor validation, verifier rejection, or a failed
verification outcome. Unverified findings are eligible for publication after explicit human
approval for the reviewed head, without changing their verification status. Legacy publish-all
skips unverified findings until approved; explicitly selecting an unapproved finding is rejected.
Verification now uses an independent, bounded Fast-tier agent with read-only repository search,
file/diff/reference reads and staged context. It has no shell, edit or finding-recording tools.
Objection-driven reinvestigation and confidence assessment remain future work; verification is
not a confidence score, and an unverified finding must not be displayed as confirmed. Ordinary
reviews can retain findings when verification fails or context is insufficient. Drafts complete when the model explicitly returns
`insufficient-context`: the finding remains visible and decidable, and can be published after
human approval. The verifier's explanation is retained alongside the reason
code and shown on the finding card. Strict drafts still fail on preflight context/budget limits,
missing verdicts, malformed output or provider errors. `Unverified` reasons distinguish
`context-unavailable`, `prompt-budget`, and model `insufficient-context`. A failed draft remains
read-only and cannot be made publishable by a human approval.

Publication can partially succeed. Inspect each finding's posted, already-posted, failed,
unknown, or not-attempted result. Unknown means reconciliation is needed, not that no external
write occurred. Use **Reconcile unknown findings** to inspect existing PR threads without
reposting. If no matching thread is observed, the outcome stays unknown; check the PR manually,
reconcile later, or start a new draft. The UI never automatically repeats a mutation.
Publication intent is stored per finding, including legacy drafts; missing observation history
stays unavailable. A known failure before the host call clears that intent, allowing an explicit
retry. If the process stops or intent cleanup cannot be persisted, the intent remains conservative
and requires reconciliation rather than another post.

The collapsed **Automatic publication (advanced)** action on the start page is separate. It
confirms an ordinary review that can publish and apply configured author-authorized fixes without
this draft approval workflow. Ordinary draft-PR and other safety gates remain in effect.

## Reading the run worklist

- **Grouping:** full PR identity (organization/project/repository/PR ID), then reviewed head,
  then runs. Numeric PR IDs from different scopes never merge.
- **Ordering:** revisions use the newest observed run timestamp, not lexical SHA order or a
  provider revision number. Runs are newest first. Unknown-head attempts have a separate group.
- **Needs attention:** active/failed runs and completed drafts with pending decisions or approved
  unpublished findings. The server filters attention before pagination. A completed review with
  findings is not an execution failure. Deferred decisions remain accessible through history.
- **Expansion:** attention groups/revisions open initially; older loaded history stays collapsed.
  Manual expansion choices survive polling and search/view changes. Search, expansion, the loaded
  window and scroll are restored when returning within the same circuit; a new circuit may reload
  the bounded window. Successful drafts offer **Continue review**; other runs open Execution.
  History does not establish technical publication eligibility or reconciliation outcomes: follow
  **Check publication / reconciliation** into the run for authoritative details.
- **Bounds:** load more up to 500 run identities across ten pages per view. Changing attention/all
  view starts a new bounded window. Search applies to loaded rows, not the entire database.
  Within a view, refreshed rows displaced by newer arrivals remain as explicitly labeled snapshots.
- **Counts:** candidates, accepted/rejected outcomes, and newly posted findings describe this run.
  Carried-forward dedupe identities are not new discoveries. Missing legacy evidence/counts remain
  unavailable rather than being shown as zero or reconstructed as fact.
- **Source metadata:** closed or inaccessible PRs do not remove durable run history. The current-head
  label is based on latest observed source metadata, not a publication-time guarantee.

Only successful ordinary reviews establish current-head coverage. Draft and Resolve runs do not;
failed reruns do not erase earlier successful ordinary coverage. The inventory API retains its
advisory coverage/eligibility fields, separate from the technician worklist's attention semantics.

## Freshness, warnings, and discovery

Inventory/source metadata uses a demand-driven, single-flight **30-second** cache shared
across dashboard users. Cold loads wait for inventory; after expiry, reads immediately reuse
last usable inventory while one shared background metadata refresh runs. Responses separately
expose `inventoryFetchedAt` and `generatedAt`, plus `inventoryStale`, `inventoryRefreshing`,
and `inventoryRefreshFailed`. Stale metadata is explicitly labeled in the UI, independently
of partial inventory. Failed refreshes retain usable inventory and a safe warning; stale
refresh retries wait 30 seconds to avoid one failing source call per client. Initial failures
are not cached. Source exceptions/credentials are never included in refresh warnings.

A cache-owned **two-minute timeout** bounds each fetch, including cold loads. This localized
budget allows organization-wide paged reads more time than the metadata TTL without blocking
operational updates once inventory exists. It is not an ADO latency SLA or an automatic-review
schedule. Fetch cancellation uses `TimeProvider` and is independent of individual HTTP waiters;
host stopping or cache disposal cancels shared work. Even a source ignoring cancellation cannot
keep the cache's pending refresh alive beyond that budget.

Operational queue/tracker/store state is merged on each read; the UI refreshes approximately
every **3 seconds while active**, or **25 seconds while idle**, without overlapping refreshes.
Accepted reruns appear queued immediately; this does not force a new Azure DevOps call.
These intervals are not an end-to-end freshness or latency SLA.

Partial inventory is marked incomplete, with safe `sourceWarnings`; summaries describe only
the retrieved rows. Missing source metadata can make eligibility Unknown. A total refresh
failure retains server-cached inventory with explicit stale/refresh-failure markers while
still merging fresh operational state. A cold failure has no inventory fallback: the inventory-picker request fails, while the history
query explicitly reports unavailable source metadata and retains durable run identities. A client
HTTP failure may retain its previous snapshot with a visible error indication. Cold inventory refreshes may make sequential cheap
linked-item-reference calls for PRs lacking inline metadata. Shared caching limits repeated
fetches but does not prove large-organization source latency is acceptable.

`DiscoverySweepWorker` remains the only periodic automatic-review mechanism. Checked-in
`config.toml` enables a 15-minute sweep in every environment unless overridden, with
`AllowAllCreators=false` and a placeholder creator ID. No `config.Production.toml` is shipped;
local overrides are also excluded from Docker builds. For an hourly production sweep, set
`Discovery__SweepInterval=01:00:00` in the deployment environment or provision a runtime
configuration override. Configure the creator allowlist and inspect the effective interval
and environment overrides before deployment; do not blindly enable all creators.
Unset/null `Discovery:SweepInterval` disables periodic sweeps. Dashboard reads never run a
sweep, whether discovery is enabled or disabled. The authenticated manual discovery API
remains a separate action.

## Restart and release limitations

The worklist uses bounded global history pages with scalar counts projected in SQLite, without
loading finding payloads into list responses. Exact UTC ticks preserve history ordering across
sub-millisecond timestamps and timezone offsets. Tracker/queue overlays cannot replace durable
terminal outcomes with stale nonterminal state. Inventory only enriches the run list; it does not
filter out closed PRs. The separate inventory endpoint retains its bounded per-PR coverage queries.

New runs retain a bounded execution journal once an existing run shell has been persisted:
actual stage start/end, observed duration, outcome, safe failure code, and run/trace correlation.
Execution is separate from the loaded stage plan. Captured context includes rulebook/review-depth
provenance and bounded summaries, uncertainties, and acceptance-criteria evidence where available;
missing model provenance stays unavailable. Raw prompts, configuration objects, and exception
messages are not diagnostic payloads.

Execution does not record agent conversation transcripts. The execution inspector shows stage
outcomes, timings and provider-reported token usage; no conversation content is retained,
searchable or downloadable. Historical metadata remains readable through the legacy model-calls
API; new runs no longer create those profiles. [Model-call profiling](model-profiling.md)
documents the legacy format and the compatibility behavior for missing profiles.

A crash before the first durable shell can leave no journal. Legacy stage history is unavailable
rather than reconstructed. Skipped attempts remain tracker-only: skipped ReviewRun rows are never
persisted and can disappear after tracker eviction/restart without changing successful coverage.

Memory-queue requests are lost on restart. With `Persistence:QueueMode=Sqlite`, durable
requests can be reclaimed after claim expiry. An independent finalized-execution marker plus a
terminal durable run is acknowledged without re-execution, restoring its Completed/Failed status
independent of any diagnostic payload that is present or absent. Already-finalized legacy profile markers
remain recognized. Otherwise execution starts from the beginning, not the last stage; diagnostic
history is not a checkpoint. Reclaim-preflight read errors preserve durable history, leave the
request unacknowledged and release the PR claim.
A consumer fault cancels sibling consumers, awaits their shutdown, and propagates the original
error through the hosted worker (fail-fast), rather than silently reducing worker capacity,
retrying or overwriting completed history. Service/lease recovery is required before reclamation.
Persisted run shells are not stage checkpoints; stale shells
can be reaped as failures. Persisted results and queue rows support status read-through;
captured journals support investigation. Neither is a checkpoint for resuming execution.

Before production release, obtain both Ubuntu and Windows CI coverage evidence, exercise
real Azure DevOps paging/partial failures and representative organization scale, and validate
the selected HTTPS topology with a real browser. Include keyboard/focus/Escape behavior,
responsive layouts, screen-reader announcements, scroll/filter retention, session expiry,
logout/reconnect, and WebSocket closure. In-process/component and fetch-module tests do not
replace those checks. Existing batching tests and simplified indexed-join query-plan checks
are not a production load benchmark or proof of the complete windowed SQL query's plan.

## Retired session-transcript data

The `/reviews/{runId}/transcript` and `/reviews/{runId}/transcript/download` routes were removed;
they are now ordinary missing routes. Retained transcript content is not dropped by service
startup: the schema-creation and access code is gone, but old `SessionTranscripts` and
`SessionTranscriptMessages` tables remain until an operator removes them. Their data no longer
receives application cleanup.

Operator runbook — requires explicit operator approval and a consistent backup first.
Complete any required export before deploying this release: the new binary removes both
export/read routes. If already deployed, stop here and agree an approved recovery/export
procedure before disposing of any retained data.

1. Inventory clients of the two removed routes and notify their owners. Export any retained
   transcripts that must be preserved using the old authenticated endpoints before deployment.
2. Stop every service instance sharing the database. Do not run old and new binaries concurrently.
3. Confirm the exact database path/volume and take a consistent backup. Backups themselves hold
   source-bearing data and need a retention/disposal decision.
4. Run only this logical schema disposal on the intended database:

   ```sql
   BEGIN IMMEDIATE;
   DROP TABLE IF EXISTS SessionTranscriptMessages;
   DROP TABLE IF EXISTS SessionTranscripts;
   COMMIT;
   ```

5. Never drop `Runs`, findings, decisions, publication journals, queue tables, `RunExecutions`,
   `ModelProfiles`, `ModelCalls` or `ExecutionActivities`.
6. Deploy and start the refactored service and confirm health, old-run visibility and execution-marker
   recovery. Startup must not recreate the transcript tables.
7. Remove transcript settings from deployment configuration outside this repository.
8. Dropping tables is logical deletion, not secure erasure: free pages, WAL files, snapshots,
   exports and backups require the deployment's approved storage/retention process. Rollback can
   recreate empty tables but cannot restore discarded content; restore backups only with awareness
   of the review/publication records they would also roll back.

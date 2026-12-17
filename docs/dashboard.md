# Review dashboard

For reviewers starting runs, deciding on draft findings, and publishing approved findings.
Operators also need the HTTPS, session-security, and restart sections. This dashboard is
part of the Service host and is separate from the Aspire telemetry dashboard.

Draft is the default mode and posts nothing automatically. Normal reviews can publish
findings, suggestions, and votes. Opening or refreshing the dashboard never enqueues work.

## Choose a task

| Task | Section |
|---|---|
| Start a review, decide, or publish | [Start, inspect, and decide](#start-inspect-and-decide) |
| Find previous runs or understand status | [Run worklist](#reading-the-run-worklist) |
| Read timings and estimate token costs | [Summary and execution](#summary-and-execution) |
| Configure HTTPS, cookies, or clients | [HTTPS and deployment](#https-and-deployment) |
| Integrate browser/API actions | [API and antiforgery](#api-and-antiforgery-reference) |
| Investigate recovery or release gaps | [Restart and release limitations](#restart-and-release-limitations) |

Use [review behavior](reviews.md) for verification/duplicate semantics and
[operations](operations.md) for deployment, discovery, and telemetry.

## Discovery recovery results

Discovery has two independent outcomes. `POST /reviews/discover` reports new-review
`enqueued` / `skipped` results and a separate `resolvePushRecoveries` list for Resolve push intents.
A draft, watermarked or otherwise ineligible PR can skip new work while recovery reconciles its stored
outcome. Recovery never runs reasoning, edits files, creates commits or retries a push; it checks
the PR claim before host writes.

Resolve recovery entries report `completed`, `unresolved`, `busy` or `failed`, with confirmed-intent,
posted-announcement, already-observed-announcement and unresolved counts. Announcement counts
include thread replies and Resolve summary comments. Partial success remains visible when a later
operation fails; an unknown or unreachable outcome stays unresolved and is never auto-reclassified.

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
| `GET /reviews/drafts/capability` | Draft availability: `{available: true, unavailableReason: null}`, independent of finding verification. |
| `POST /reviews/drafts` | Submit an explicitly requested read-only draft. |
| `GET /reviews/{runId}` | Safe status read-through from tracker, queue, then durable run. |
| `GET /reviews/{runId}/details` | Finding payloads, verification evidence, human decisions, and publication audit. |
| `GET /reviews/{runId}/model-calls?after=0&count=50` | Terminal-only metadata pages; active, legacy, expired, truncated, incomplete and observed-empty states are explicit. |
| `GET /reviews/{runId}/agent-trace/{stage}` | Explicit, no-store read of the latest retained sanitized export matching the run's kind and stage; see [trace reads](api.md#agent-trace-reads). |
| `POST /reviews/{runId}/decisions` | Save a revision-scoped decision using its expected version. |
| `POST /reviews/{runId}/decisions/batch` | Save 1–500 explicit unique findings with per-item versions and outcomes under one PR claim. |
| `GET /reviews/{runId}/decisions/history?findingId=…` | Latest 100 immutable decisions for one run-local finding, loaded on demand. |
| `POST /reviews/{runId}/compare` | Refresh comparison for eligible unpublished draft findings with `{headSha}`; no approval or PR-host writes. |
| `POST /reviews/{runId}/publish` | Explicit nonempty selected approved findings and expected approval versions. |
| `POST /reviews/{runId}/reconcile` | Explicitly inspect existing threads and repair publication audit; never posts findings. |
| `POST /reviews` | Normal review, which may publish findings, deterministic suggestions, and a vote; never edits code. `forceReview` defaults to false. |

Reads use the status rate-limit policy; submissions, decisions, comparison, publication, and
reconciliation use the submission policy.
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
or nonmanual submission. Only the separate **Same-head rerun** action sets it after confirmation;
the normal enqueue action keeps it false.
Explicit manual read-only ReviewDraft runs independently allow draft PRs and already-reviewed
heads without `forceReview`; this does not change ordinary automatic-review or Resolve gates.
Draft reviews remain available with `VerifyFindings:Enabled=false`; the option controls only
the verification stage, not the Start review modes or submission availability.

Submission responses remain: 202 `{runId, statusUrl}`, 400 invalid request/antiforgery,
401 missing or invalid authentication, 409 another run owns the PR (conflicting `runId`
when available), 429 rate limited, and 503 queue full/unavailable. An accepted run can
subsequently skip, including when the PR is a draft. Rerun availability is advisory;
the submission-time claim check is authoritative under races.

The opt-in [OpenAPI endpoint](api.md#openapi-and-scalar) includes
the optional submission flag and dashboard response schema; this reference additionally
documents the browser cookie/antiforgery boundary.

## Start, inspect, and decide

1. Choose **New review** to open `/dashboard/start`. Search the retrieved PRs,
   including draft PRs and already-reviewed heads, then select a PR. An active PR claim prevents a second run.
2. Choose between the equally visible **Draft review** (default) and **Normal review** modes, then
   choose **Enqueue draft review** or **Enqueue normal review**. Draft posts nothing automatically;
   finding verification is optional. Normal requires confirmation because it can publish findings,
   deterministic suggestions, and a vote. It never applies code changes. Normal enqueue does not
   force a rerun: draft PRs skip and an
   already-reviewed head may skip. Accepted submission opens `/dashboard/runs/{runId}`; it does not
   mean analysis has completed. **Same-head rerun** is a separate, explicitly confirmed force action.
3. Inspect the **Findings** board and open a card for modal details. **Execution** shows recorded
   stages; **Summary** shows the conclusion and captured provenance. Compare candidate evidence with
   the independent verification, human-decision and publication states.
4. Use the finding's decision footer: **Approve**, **Reject**, or **More → Defer**. Use **More → Edit decision / reason**
   to edit an optional reason. Reject opens the required reason form. Approval does not post;
   rejection is internal and never closes a thread or posts a rebuttal. Decisions are scoped to
   this run's reviewed revision and do not silently suppress findings on later revisions.
5. Choose **Post approved to Azure DevOps (N)** in the run header, where N is the eligible count,
   not a shortcut key. This includes all eligible approved findings in the run, ignoring board filters.
   Review the frozen preview's titles/locations, reviewed head, approval versions and exclusions before
   confirming. The server checks approval versions, the PR claim, and the current head again. If the
   head changed, start a new draft. The UI sends explicit nonempty IDs and versions; an empty selection
   is never interpreted as publish all in the technician API.

### Duplicate findings

Finding evidence shows the latest PR-discussion comparison: **Duplicate**, **Uncertain** or **NoMatch**,
with matching thread IDs, a reason and check time. Clear duplicates receive no repeated finding comment or
automatic fix; uncertain matches retain normal eligibility. Comparison is independent of validation and approval.

Draft publication checks fresh discussions again before posting. Approving a finding alone neither
runs that check nor overrides a duplicate. A fresh check can clear suppression when the covering discussion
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
**Run info** exposes full identifiers, observed-head metadata and **Refresh**. Source/head warnings share one
notice with expandable details; a changed head blocks posting, while an unknown head still requires the server check.
Human-decision counts are separate from run completion, and unavailable observation counts stay unavailable.

Search stays visible. **Filters** contains Pipeline, Publication, Severity and Order; its count indicates
non-default Pipeline, Publication and Severity filters even when the panel is closed. Closing the panel
retains filters. Findings use one board: there is no Queue/Board switch, selection checkbox or width preference.
Open a card to read evidence and make an individual decision in a modal, with **Previous** and **Next** controls.
The modal's navigation order is captured from the matching findings when opened. Save or discard an unsaved
reason before moving to another finding; closing a dirty modal asks before discarding it.

Snippets use a contrasting, scrollable code panel. The location header is the stored file anchor; gutter numbers
are explicitly snippet-relative and do not claim a file-line mapping. Suggestions retain their original text and
whitespace. Snippets and suggestions are encoded text, not evaluated HTML or Markdown. Verification evidence,
original/accepted payload details and provenance are expandable. Blocking validation/verification evidence opens
by default. **Decision history** loads only on request, inside the focused finding, not under a different finding.

### Decision board

Draft findings are grouped into Pending, Approved, Rejected and Deferred columns. Pipeline acceptance,
verification and publication remain separate labels; approval is not proof of technical validity.
Ordinary and Resolve runs are read-only and instead use Accepted, Filtered out and Unavailable columns
for pipeline outcomes, not human decisions.

Use a card's **Move to…** select with keyboard, mouse or touch, or drag one card to a column.
A move targets only that card. Rejected opens the required-reason composer for that one card;
cancel writes nothing. On phones, **Column** switches the visible column without precision dragging.

Placement changes only after authoritative data confirms the versioned decision. During a save,
the original placement remains visible. Conflicts keep current placement and unsaved reasons;
review the current version before submitting again. Approval and dragging never publish comments,
and moving a posted finding never retracts its thread. Real-browser drag, focus, touch, reflow
and assistive-technology validation remain release gates.

### Keyboard, preferences, and focus

On a focused board card, Up/Down and Home/End navigate matching findings; Enter opens details.
Escape closes commands or finding details without silently discarding an unsaved reason.
`/` focuses loaded-finding search. **Commands** or Ctrl/Cmd+K opens a searchable, scoped command
palette with ordinary button alternatives and reasons for unavailable actions. Type to filter;
Up/Down moves focus through enabled results, Home/End moves to the first/last result when a result
is focused, and Enter activates the focused result. Enter in palette search opens the first available
match only after server-side filtering catches up. Tab reaches every action. Commands include
individual decisions, matching-Pending batches, posting approved findings, and New review / New
draft review / New normal review.

Every command panel also offers **Needs attention** and **Recent runs** sections, independent of
the current worklist view. Opening Commands reads two authenticated snapshots of up to 20 runs
apiece; typing filters those snapshots by PR title, full PR identity, repository, run ID, head, kind,
and state without more HTTP reads. Duplicate run IDs appear once, using the newer response's
observation, and each section is newest first. Newer PR metadata updates all loaded runs with that
full PR identity, including runs seen only in the older snapshot. This is not a full-archive search. Metadata warnings,
unknown heads and loading failures remain explicit; closing the panel cancels pending reads, and
reopening refreshes the snapshots. Run selection only navigates to the same destination as its
worklist link. It never submits a review, changes a decision or posts findings, and is blocked while
unsaved decision reasons or an in-flight save need attention.

Single-letter shortcuts are **off by default**. Enable them in Commands for J/K navigation,
A approve, R reject, D defer, N New review (not publication), and ? help. The worklist and navigation
panels also expose the setting for N; it preserves the independent advance-after-save preference.
Letter commands do not capture typing or IME composition in editable fields. Ctrl/Cmd+K remains
the primary command entry point; `/` focuses search without enabling letter shortcuts.
Scopes are modal-aware: finding commands can run within their own details modal, but an unrelated
confirmation or rejection dialog blocks background commands; palette typing does not trigger actions.

**Advance after a confirmed save** is on by default; turn it off to stay. Advancement waits for a
confirmed individual save and successful authoritative refresh, follows the modal's frozen matching order,
and announces completion without changing filters. Bulk saves and card moves do not advance through items.

Color theme defaults to System, with immediate Light/Dark overrides. Browser storage contains only
theme and shortcut/advance preferences plus the selected price model and cached public rates, not finding content, reasons, run-cost payloads or credentials.
Run-local filters, focus and drafts stay in circuit memory across reads and run-section changes,
not durable cross-device storage. Real-browser focus, modal restoration and touch checks remain open.

### Pending bulk decisions

The Pending column offers **Approve pending (N)** and **Reject pending (N)**, labeled
**matching pending** when search or filters are active. They cover eligible Pending cards matching
the current filters, including offscreen cards, not Approved/Rejected/Deferred cards or hidden
nonmatching cards. There is no selection step or bulk defer/reset action. Unsaved individual drafts
are excluded. Only successful completed draft runs are editable. More than 500 eligible matches
blocks the batch; narrow the filters. Bulk actions never advance the focused finding or post comments.

Approval opens a preview with titles/locations and exclusions. It freezes IDs, reviewed head and
expected decision versions; later filtering or refreshes cannot add findings. If versions change,
cancel and review a new preview rather than applying the stale request.

Rejection opens a composer pinned to the original eligible IDs and versions. Enter a shared reason
and optional per-finding overrides. A nonblank override wins; clearing it restores the shared reason.
Every effective reason must contain 1–2,000 characters after trimming. Confirmation freezes the reasons
with the IDs and versions. Cancel or leaving the run warns before discarding edited reasons.
Confirmed saves leave the composer; unresolved items keep their reasons and original versions.
Review current decisions, explicitly discard the unresolved draft, and compose a new batch to retry.

The batch API still requires `headSha` and a nonempty `selections` array (maximum 500).
Each selection contains `findingId`, `expectedVersion`, `state`, and `reason`. IDs must be unique
and belong to the run; each rejection must supply its own nonblank effective reason.

Read `errorCode` and every entry in `items`, even with HTTP 200: operational failures can
return a structured partial response. `Saved` confirms a new immutable version; `Conflict`
means the version was stale; `Invalid` means the member/state/version/reason was invalid;
`NotAttempted` means no append was started; `Unknown` means an append might have saved.
Envelope, authentication, eligibility and reviewed-head failures write nothing. A stale item
or invalid reason does not block valid peers. Claim loss, cancellation or storage failure
stops further processing. No automatic retry occurs. Confirmed saves are retained; unresolved
items require inspection rather than an automatic resubmission. After an unconfirmed transport
outcome, refresh authoritative data and inspect decisions before another save.

A human approval cannot override failed anchor validation, verifier rejection, or a failed
verification outcome. Unverified findings are eligible for publication after explicit human
approval for the reviewed head, without changing their verification status. Legacy publish-all
skips unverified findings until approved; explicitly selecting an unapproved finding is rejected.
With verification disabled, accepted model-generated findings remain `Unverified` with `not-run` evidence
and likelihood `Unknown`. They can still be approved, but are never displayed as confirmed.
When enabled, verification uses an independent, bounded Fast-tier agent with read-only repository search,
file/diff/reference reads and staged context. It has no shell, edit or finding-recording tools.
Objection-driven reinvestigation and confidence assessment remain future work; verification is
not a confidence score, and an unverified finding must not be displayed as confirmed. Ordinary
reviews can retain findings when verification fails or context is insufficient. Drafts complete when the model explicitly returns
`insufficient-context`: the finding remains visible and decidable, and can be published after
human approval. The verifier's explanation is retained alongside the reason
code and shown on the finding card. With verification enabled, drafts still fail on unavailable
preflight evidence, missing verdicts, malformed output, or provider errors. Current preflight reasons include
`context-unavailable` and `rule-unavailable`; model abstention uses `insufficient-context`.
Older stored evidence can contain the retired `prompt-budget` reason; current verification
has no starting-prompt character budget. A failed draft remains read-only and cannot be
made publishable by human approval.

**Excluded approved findings** and the publication confirmation explain omissions: already posted,
unknown publication outcome, technical ineligibility or an unsaved decision draft. Only an eligible,
approved, unpublished finding enters the frozen request; visible filters cannot narrow that run-wide scope.

Publication can partially succeed. Inspect each finding's posted, already-posted, failed,
unknown, or not-attempted result. Unknown means reconciliation is needed, not that no external
write occurred. Use **Reconcile unknown findings** to inspect existing PR threads without
reposting. If no matching thread is observed, the outcome stays unknown; check the PR manually,
reconcile later, or start a new draft. The UI never automatically repeats a mutation.
Publication intent is stored per finding, including legacy drafts; missing observation history
stays unavailable. A known failure before the host call clears that intent, allowing an explicit
retry. If the process stops or intent cleanup cannot be persisted, the intent remains conservative
and requires reconciliation rather than another post.

### Summary and execution

**Summary** replaces the old Context tab. It presents the review conclusion, verification and
limitations, open questions, and acceptance-criteria status/evidence where captured. PR summary and
technical provenance are expandable. Identity, reviewed/latest-observed heads and durable candidate
counts are shown separately. Rulebook version, review depth, provider/model/tier provenance,
source/target revisions and file counts are captured evidence, not inferred configuration.
Missing legacy data stays unavailable; bounded context truncation is labeled.

**Execution** is a stage profiler. Switch between **Timeline** and
**Duration table**; the table can sort chronologically or slowest/fastest first. Bars share one
elapsed-time axis: position is start offset and length is observed duration, not completion progress.
Select a stage for outcome, duration, token usage and cost details. Up/Down and Home/End navigate stage
rows; previous/next failed-stage controls appear only for recorded failures. Human-readable units
are used by default; **Technical details** exposes exact counts, milliseconds, timestamps, failure
codes and run/trace correlation. Missing or partial timing/usage stays unavailable, not zero.
Planned stages are separate and do not prove execution.

For **Analyze changes**, **Verify findings**, **Triage comments**, and **Apply fixes**, the stage
inspector offers **View agent trace** next to its **Technical details** section. The button opens a
modal labeled with the selected stage. Opening it explicitly requests the newest matching private
export from the Service's [trace directory](operations.md#local-agent-traces); no local folder or
file selection is needed. The backend searches only the requested run's directory and matches its
recorded run kind and stage. Newest means latest pass start time, then end time, then pass ID as a
deterministic tie-breaker; a newer failed/cancelled pass is never replaced by an older successful one.

**Refresh trace** searches again after an export; there is no background polling. Disabled collection,
missing/expired exports and read failures have distinct messages. Collection remains opt-in, and
missing exports are not proof that the stage did not run. Searches refuse partial results on read
or budget failures; see [trace-read bounds](api.md#agent-trace-reads). For older passes or runs above
these limits, an operator can still inspect the private exports directly in a trusted editor.
**Close trace**, Escape, or switching run/stage aborts pending requests and clears the viewer.
Closing restores focus to its button when that button still exists.

Outcome, profile and message count appear above a chronological reading column. **Pass details**
exposes the pass ID and UTC times; **About this trace** holds run/stage identifiers and capture
limitations. User and assistant text is visible with role labels; tool calls/results and
provider-exposed reasoning summaries are expandable. All content is plain text, not evaluated
HTML/Markdown. There is no message composer or agent interaction. Missing tool results, truncation
and reported redaction are explicit. Omission counts are lower bounds; redaction does not guarantee
removal of all secrets. History is not an exact request log, hidden chain-of-thought, or proof of
stage/run completion.

The authenticated endpoint serves only the sanitized export projection with `Cache-Control: no-store`,
never arbitrary paths or raw SDK sessions. Readable content stays in a JavaScript-owned browser view,
not the Blazor circuit, application logs or browser storage. Closing does not delete the original
file. Viewing adds no transcript database and never authorizes replay.

### Aggregate token-cost estimates

Open **Estimate token costs** in Execution. Click **Load model prices**, then choose an OpenAI
text model to prefill **Input USD per 1M tokens** and **Output USD per 1M tokens**, or enter rates
manually. **Refresh prices** fetches the latest catalog on request; opening a run uses cached prices
without a network request. The Razor view calculates:

```text
(input tokens / 1,000,000 × input rate) + (output tokens / 1,000,000 × output rate)
```

The same rates apply to the run summary and stage waterfall/table/inspector. Calculations use
existing recorded input/output counts, not prompt sizes or total tokens substituted for input.
Missing rates or counts show **Cost unavailable**; known zero remains zero. The run amount sums
only stages with valid input/output counts and shows how many recorded stages were priced.
Failed stages and underlying call capture may still be partial.

This is an **approximate API-equivalent token value, not a bill**. One rate pair applies to all
stages: mixed models, cached-input discounts, service tiers, context pricing, tools, images,
taxes, negotiated discounts and subscription allowances are not accounted for. Choose rates
accordingly; the chosen model is a pricing assumption for every run, not inferred historical model identity.

The browser fetches `https://models.dev/api.json` directly without credentials or a referrer.
Only bounded OpenAI text-model input/output prices enter the picker. This community-maintained
catalog is not a billing authority; cached fetch time is visible. A failed refresh keeps cached
prices with a warning and does not change review execution.

The selected model and public catalog are stored in this origin's browser storage, surviving run
navigation, page reloads and service restarts (a restart still requires login). This is not a shared
server setting. Manual edits clear the remembered model; manual overrides and run estimates are
not saved. If storage is blocked, selection works for the current page with a warning. Historical
runs are recalculated using the selected or entered rates, without pinned historical pricing.
No review-worker, agent, provider-adapter, diagnostic-schema or server persistence changes are
needed. Detailed profiling and transcript capture remain disabled.

## Reading the run worklist

- **Grouping:** full PR identity (organization/project/repository/PR ID), then reviewed head,
  then runs. Numeric PR IDs from different scopes never merge.
- **Ordering:** PR groups use their newest observed run timestamp, without attention priority.
  The displayed age uses that same timestamp. **All recent** summarizes the newest run;
  **Needs attention** links to an actionable run. Revisions and runs are newest first, not
  lexical SHA order or provider revision number. Unknown-head attempts have a separate group.
- **Needs attention:** confirmed completed or abandoned PRs never qualify, regardless of run
  outcome or outstanding draft decisions. This is a worklist filter: it does not delete history,
  cancel queued/running work, release claims, or alter discovery recovery. For active or unknown
  PR states, queued/running/incomplete executions remain visible on any head. Failures and completed
  drafts with pending decisions or approved unpublished findings qualify only on the current head,
  or when head comparison is unknown. Superseded terminal runs remain accessible in history without
  flagging the PR. Missing source or reviewed-head metadata shows **Head status unknown**; the
  newest reviewed revision is never assumed to be current. SQL selects attention candidates; the
  server applies lifecycle and head filtering before response pagination, scanning further candidates
  as needed. A completed review with findings is not an execution failure.
- **Expansion:** attention groups/revisions open initially; older loaded history stays collapsed.
  Manual expansion choices survive polling and search/view changes. Search, expansion, the loaded
  window and scroll are restored when returning within the same circuit; a new circuit may reload
  the bounded window. Successful drafts offer **Continue review**; other runs open Execution.
  Closed PRs offer **Open historical run**, preserving access without suggesting pending work.
  History does not establish technical publication eligibility or reconciliation outcomes: follow
  **Check publication / reconciliation** into the run for authoritative details.
- **Bounds:** load more up to 500 run identities across ten pages per view. Changing attention/all
  view starts a new bounded window. Search applies to loaded rows, not the entire database.
  A successful attention refresh replaces the loaded window so resolved or superseded items
  disappear; a failed refresh keeps the previous snapshot. **All recent** retains rows displaced
  by newer arrivals as explicitly labeled snapshots and updates their PR title, repository, lifecycle,
  and head comparison when fresh metadata for that PR is present in the loaded pages.
- **Counts:** candidates, accepted/rejected outcomes, and newly posted findings describe this run.
  Carried-forward dedupe identities are not new discoveries. Missing legacy evidence/counts remain
  unavailable rather than being shown as zero or reconstructed as fact.
- **Source metadata:** PR lifecycle labels are separate from run outcomes: **PR active**, **PR
  completed**, **PR abandoned**, or **PR status unknown**. PRs missing from open inventory receive a
  cheap per-PR host lookup for title, repository, link, head and authoritative state, including closed
  PRs. Missing/inaccessible metadata is unknown, never evidence of closure—even if the retrieved
  open inventory is complete. **All recent** and command-panel recent history retain named, labeled
  closed runs when metadata is available. The current-head/lifecycle observations do not establish
  publication eligibility or authorize any host write. History items expose `pullRequestState` as
  `0` Unknown, `1` Active, `2` Completed, or `3` Abandoned, separately from `run.state`.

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

The worklist's per-PR metadata cache is separately bounded to **500 PR identities**, with at most
**four** host lookups in flight and a **ten-second** budget per lookup, including its wait for a
slot. Both known and unavailable results expire after 30 seconds; concurrent readers share a
lookup, and one cancelled HTTP waiter does not cancel other readers. After ten seconds a history
request starts no further lookup batches; unchecked states remain unknown with a safe warning.
Timeouts, capacity limits, missing/forbidden PRs and failed lookups never imply closure. Host stop
or cache disposal cancels shared lookups. Source metadata is observational and can lag host changes;
refresh/reopening command panels re-reads it subject to these cache lifetimes.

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
outcomes, timings and provider-reported token usage, not conversation content. Separately opt-in
[local agent traces](operations.md#local-agent-traces) remain private files. The explicit trace
viewer described above reads bounded sanitized exports through an authenticated, no-store endpoint;
there is no transcript database or general filesystem browser.
Historical metadata remains readable through the legacy model-calls
API; new runs no longer create those profiles. [Model-call profiling](model-profiling.md)
documents the legacy format and the compatibility behavior for missing profiles.

A crash before the first durable shell can leave no journal. Legacy stage history is unavailable
rather than reconstructed. Skipped attempts remain tracker-only: skipped ReviewRun rows are never
persisted and can disappear after tracker eviction/restart without changing successful coverage.

Durable requests can be reclaimed after queue-lease expiry. Each attempt uses a fencing token, so
an expired worker cannot renew or acknowledge a successor's claim. An independent finalized-execution
marker plus a terminal durable run is acknowledged without re-execution, restoring its Completed/Failed status
independent of any diagnostic payload that is present or absent. Already-finalized legacy profile markers
remain recognized. Once committed, that terminal result remains authoritative even if the old
attempt subsequently loses its lease or observes a finalization error; the late failure is logged,
not used to overwrite completed history. Otherwise execution starts from the beginning, not the last stage; diagnostic
history is not a checkpoint. Reclaim-preflight read errors preserve durable history, leave the
request unacknowledged and release the PR claim.
A consumer fault cancels sibling consumers, awaits their shutdown, and propagates the original
error through the hosted worker (fail-fast), rather than silently reducing worker capacity,
retrying or overwriting completed history. Service/lease recovery is required before reclamation.
Persisted run shells are not stage checkpoints; stale shells
can be reaped as failures. Persisted results and queue rows support status read-through;
captured journals support investigation. Neither is a checkpoint for resuming execution.

Current Resolve pushes persist immutable run-scoped intents before the external write.
Unconfirmed or unreplied intents block further Resolve work and are protected from retention.
Discovery can confirm remote ancestry and reconcile captured replies/summary without edits or
another push. Unreachable commits remain unresolved for operator disposition; absence is not
proof of a rejected push. Legacy `PushUnconfirmed` action evidence lacks those immutable intents
and remains fail-closed. Follow the [uncertain-push runbook](resolution.md#recover-an-uncertain-push).
After a confirmed reply, lease loss can leave an optional bot-thread status update unapplied
without reposting the reply. Existing unkeyed review summaries can still duplicate on replay;
write fencing does not provide blanket exactly-once publication.

Before production release, obtain both Ubuntu and Windows CI coverage evidence, exercise
real Azure DevOps paging/partial failures and representative organization scale, and validate
the selected HTTPS topology with a real browser. Include keyboard/focus/Escape behavior,
responsive layouts, physical touch, assistive technology and screen-reader announcements,
scroll/filter retention, session expiry, logout/reconnect, and WebSocket closure. Exercise native
focus, modal reflow and full keyboard-only review/enqueue journeys, plus live Azure DevOps
submission and publication on an explicitly authorized test PR. In-process/component and
fetch-module tests do not replace those checks. Existing batching tests and simplified
indexed-join query-plan checks are not a production load benchmark or proof of the complete
windowed SQL query's plan.

The token-cost calculator also needs a real-browser price-fetch/rendering check. Its one-rate
mixed-model, cache, tier and historical-price limitations remain as documented under
[Aggregate token-cost estimates](#aggregate-token-cost-estimates); it estimates API-equivalent
value, not subscription charges.

## Retired session-transcript data

This disposal runbook is for operators holding an old database or backup. It does not remove
the [fresh-database deployment requirement](database-migrations.md#fresh-database-deployment)
or make an unsupported old schema adoptable. New deployments create no transcript tables.

The `/reviews/{runId}/transcript` and `/reviews/{runId}/transcript/download` routes were removed;
they are now ordinary missing routes. Retained transcript content is not dropped by service
startup: the schema-creation and access code is gone, but old `SessionTranscripts` and
`SessionTranscriptMessages` tables remain until an operator removes them. Their data no longer
receives application cleanup.

Operator runbook: requires explicit operator approval and a consistent backup first.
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

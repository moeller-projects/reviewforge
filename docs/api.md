# API, CLI, and MCP

For client developers and agent-chat users submitting work to an already configured Service.
All clients use `https://localhost:9090` by default. Configure and trust HTTPS first;
do not disable certificate verification. [Local setup](../README.md#run-it) is separate from
[container certificate provisioning](dashboard.md#docker-certificates).

## Authentication

Send `X-Api-Key` with a key from the Service's `REVIEWFORGE_API_KEYS` environment variable.
The server accepts comma- or semicolon-separated keys for rotation. `Api:Keys` is not a
runtime key source. Keys are shared credentials, not per-project user identities.

Dashboard sessions are accepted only on the routes listed in the
[session and antiforgery reference](dashboard.md#api-and-antiforgery-reference).
Cookie-authenticated POSTs require an antiforgery token. Discovery, resolution submission,
and MCP remain API-key-only. An invalid explicit key is not rescued by a valid cookie.

The `api_key` query parameter is accepted only at `/mcp` for clients unable to send headers.
Prefer headers: URLs can appear in request logs. It is not a dashboard-login or REST alternative.

## Submit and inspect a run

| Route | Purpose |
|---|---|
| `POST /reviews` | Submit a normal review; can publish comments and votes |
| `POST /reviews/drafts` | Submit a read-only draft; finding verification is optional |
| `POST /resolutions` | Submit an opt-in code-edit run; requires `Resolve:Enabled=true` |
| `GET /reviews/{runId}` | Read status through tracker, durable queue, then stored run |
| `GET /reviews/{runId}/details` | Read finding evidence, decisions, and publication audit |
| `GET /reviews/{runId}/agent-trace/{stage}` | Explicitly read the newest sanitized local trace export for one stage |
| `POST /reviews/discover` | Sweep new work and recover pending Resolve push intents; can cause host writes |
| `GET /health` | Unauthenticated, store-backed readiness |
| `GET /alive` | Unauthenticated liveness |

A normal submission body is:

```json
{
  "org": "my-org",
  "project": "my-project",
  "repositoryId": "my-repository-id",
  "prId": 1234,
  "forceReview": false
}
```

`org` identifies the PR scope; it does not reconfigure the server's ADO connection.
`forceReview` defaults to false. True bypasses only same-head suppression for a manual
normal review. Draft checks, claims, authorization, head pinning, and push safeguards remain.
Manual drafts independently allow draft PRs and already-reviewed heads without this flag.
Draft submission is available regardless of `VerifyFindings:Enabled`; that option controls only
the verification stage. `GET /reviews/drafts/capability` retains `{available, unavailableReason}`
and returns `available=true`, `unavailableReason=null` independently of verification.

| Status | Submission result |
|---|---|
| 202 | Accepted: `{runId, statusUrl}`; analysis has not necessarily started |
| 400 | Invalid request, or invalid antiforgery token on a cookie-authenticated action |
| 401 | Missing/invalid authentication |
| 409 | PR already in flight; conflicting run ID is included when available |
| 429 | Rate limited |
| 503 | Queue full or unavailable |

An accepted normal request may subsequently skip at its gate. Skipped attempts are transient;
queued and finalized stored runs support status reads across restarts. An HTTP success on a
batch decision or publication response does not imply every item succeeded. Inspect structured
item outcomes and reconcile unknown writes instead of retrying automatically. See the
[dashboard API contract](dashboard.md#api-and-antiforgery-reference) for decisions, comparison,
publication, reconciliation, and history routes.

Submission defaults are 10 requests per 60 seconds; status defaults are 600 per 60 seconds.
Rate limiting occurs before endpoint-key authentication and partitions by remote IP, never by
an unverified presented key. A proxy without trusted client-IP forwarding makes its clients
share a partition. Trusted forwarded-header processing is not configured in the shipped host.

## Agent trace reads

`GET /reviews/{runId}/agent-trace/{stage}` accepts an API key or valid dashboard session and uses
the status rate limit. `stage` must be exactly `ExecuteReasoning`, `VerifyFindings`,
`TriageComments`, or `ApplyFixes`. The server uses the run's recorded kind, never a client-supplied
kind or filesystem path. Run details do not embed trace content or host paths.

Responses use `Cache-Control: no-store`:

- 200 `{state: "available", trace: {...}}`: schema-v1 sanitized export, including its pass ID.
- 200 `{state: "disabled", trace: null}`: collection is disabled; no directory read occurs.
- 200 `{state: "not-found", trace: null}`: no valid, unexpired export matches this run/kind/stage.
- 400 `invalid-trace-stage`, 404 `run-not-found`, or 503 `trace-unavailable`: safe `code` response.
- 401 and 429 retain the existing authentication/rate-limit behavior.

The reader visits only `<AgentTrace:Directory>/<runId:N>`, rejects linked paths (including
ancestors), and considers generated pass-ID JSON filenames only. It validates schema, history
coverage, filename/pass-ID agreement and bounded message/content shape. Latest is ordered by
pass start, end, then canonical pass ID, independently of pass outcome. Malformed or mismatched
exports are ignored; unreadable/oversized files or budget exhaustion refuse the whole lookup,
never a partial selection. Each lookup is limited to 512 entries, 32 MiB total, 8 MiB per file,
and a cooperative two-second deadline. Filesystem syscalls can exceed cooperative deadlines.
Expired exports are unavailable even before the next housekeeping deletion.

This explicit read exposes sensitive retained history to authenticated clients. It adds no
transcript database, arbitrary-path access, hidden reasoning, raw SDK session export, automatic
publication, or replay authorization. Collection remains [opt-in](configuration.md#local-agent-traces).

## CLI

The thin CLI supports normal submission and status. It has no draft or Resolve command.
Run from the repository root; `dotnet run` builds the CLI instead of assuming its DLL exists.
Set `REVIEWFORGE_API_KEY` (singular) securely in the client environment. This differs from
the server's plural `REVIEWFORGE_API_KEYS` setting.

```bash
dotnet run --project src/ReviewForge.Cli -- submit \
  --org my-org --project my-project --repo my-repo --pr 1234

dotnet run --project src/ReviewForge.Cli -- status --run-id <guid>
```

Replace `<guid>` with the returned run ID. `--service-url` changes the base URL. `--api-key`
overrides the environment key, but command-line secrets may be visible in process listings
and shell history.

## MCP tools

Connect a Streamable HTTP MCP client to `https://localhost:9090/mcp` with `X-Api-Key`.
MCP uses the status rate-limit policy because JSON-RPC messages are POSTs, including reads.
Submissions and status delegate to the same Service logic as REST; conflicts and a full
queue are reported, never retried internally.

| Tool | Contract |
|---|---|
| `enqueue_review(org, project, repositoryId, prId)` | Normal submission: `{accepted, runId, statusUrl, error}` |
| `enqueue_review_draft(org, project, repositoryId, prId)` | Same submission shape for a read-only draft; verification is optional |
| `enqueue_resolution(org, project, repositoryId, prId)` | Same submission shape for an enabled Resolve pipeline |
| `get_review_status(runId)` | Run status or null |
| `get_review_findings(runId)` | Findings with stable `findingId`, verification status/explanation, and unverified evidence; legacy metadata can be null |
| `publish_review_findings(runId, findingIds?)` | Explicitly publish selected findings; omitted IDs mean all eligible findings |
| `list_open_prs(project?, repositoryId?, maxResults=100)` | Bounded open PRs with title, author, draft, and branch fields; narrow filters when `truncated=true` |

When verification is disabled, accepted model-generated findings remain unverified with `not-run`
evidence, not confirmed. Unverified findings require current-head human approval. MCP publish-all
skips them until approved; rejection and failed verification remain blocked. Publication rechecks fresh
threads and the reviewed head, and reconciles findings already posted. MCP publish-all is
different from the technician API, which requires an explicit nonempty approved selection
and expected approval versions.

For Node/Bun certificate trust, see [client trust setup](dashboard.md#https-and-deployment).

## OpenAPI and Scalar

Schema publication is off by default. With `ApiDocs:Enabled=true`:

- `GET /openapi/v1.json` returns the OpenAPI 3.x document.
- `GET /scalar/v1` opens the Scalar reference UI.

Title/version use `ApiDocs:Title` and `ApiDocs:Version`. Configure environment API keys before
startup; normal authenticated startup fails without them. The opt-in docs are not a reason
to enable development authentication bypass in production.

Sources: [REST routes](../src/ReviewForge.Service/Api/Endpoints.cs),
[CLI](../src/ReviewForge.Cli/Program.cs), and
[configuration defaults](configuration.md#discovery-api-and-historical-cleanup).

# Operate ReviewForge

For operators responsible for availability, credentials, data retention, and PR-host writes.
Use [configuration](configuration.md) to look up settings and [development](development.md)
for the local Aspire workflow.

## Deployment prerequisites

Before starting a deployment:

1. Run exactly one Service instance per database. PR claims and dashboard sessions are
   process-local; a shared database or sticky load balancer does not make multiple instances safe.
2. Follow the [fresh-database deployment requirement](database-migrations.md#fresh-database-deployment).
   Preserve old data; never reset a database as incidental configuration cleanup.
3. Provision HTTPS and client trust using [HTTPS and deployment](dashboard.md#https-and-deployment).
   TLS termination followed by HTTP to this host is unsupported as shipped.
4. Supply credentials through the environment and review the complete authorization arrays.
   Use a dedicated service identity, especially for Codex refresh tokens and Resolve verification.
5. Set the intended discovery policy. The shipped config enables a 15-minute sweep with a
   non-authorizing placeholder creator ID; it is not a production author policy.
6. Decide separately whether to enable verification, deterministic suggestions, or Resolve.
   [Resolve verification commands](resolution.md#pipeline-and-edit-boundaries) execute PR content
   with host privileges and need isolation.

The Compose deployment additionally requires `ADO_ORG_URL`, `ADO_PROJECT`,
`REVIEWFORGE_ADO_PAT`, `REVIEWFORGE_API_KEYS`, and the three TLS variables described in the
[certificate guide](dashboard.md#docker-certificates). `REASONING_PROVIDER` and
`REASONING_MODEL` select the provider and Full model; Fast inherits unless configured separately.
For OpenAI, supply `OPENAI_API_KEY`; for Codex, provision the mounted OAuth directory.

After provisioning those inputs, run from the repository root:

```bash
docker compose up --build -d
docker compose logs -f reviewforge
```

The image is locally built, non-root (uid 1654), and uses a read-only root filesystem,
`tmpfs /tmp`, dropped capabilities, and `no-new-privileges`. Host port 9090 binds to loopback
unless `REVIEWFORGE_BIND` changes it. Preserve those controls and the validating HTTPS healthcheck.

## Storage and credentials

| Location in Compose | Purpose |
|---|---|
| `/var/reviewforge/reviewforge.db` | SQLite store, queue, decisions, execution markers, and publication/push evidence |
| `/var/reviewforge/work/checkouts/<repository>/<head>` | Pooled review checkouts |
| `/var/reviewforge/work/mirror/<repository>` | Local mirrors; idle-checkout eviction does not remove them |
| `/var/reviewforge/work/findings/{runId}.jsonl` | Per-run finding artifacts |
| `/var/reviewforge/work/external-repositories/` | Opt-in organization-wide default-branch snapshots and separate Git mirrors; no disk budget |
| `/home/app/.codex` | Read-write OAuth credential directory |
| `/https/reviewforge.pfx`, `/https/ca.pem` | Read-only server certificate and healthcheck trust anchor |

The named `reviewforge-data` volume owns `/var/reviewforge`. Inspect checkouts with
`docker compose exec reviewforge ls /var/reviewforge/work/checkouts`.

Codex rotates `auth.json` through temp-file creation and atomic move. Mount the directory,
not the file, and permit writes by uid 1654. Keep the directory owner-only and the file mode
600 on Unix. The service tightens file permissions on load/persist; it does not set the
parent directory's mode. Changing ownership of a developer's personal credential directory
also affects their tools; prefer dedicated service-account credentials.

Use a local filesystem for SQLite WAL with working advisory locks. `Persistence:JournalMode=Delete`
is available for unsuitable filesystems. Back up consistently and include the storage system's
WAL/backup rules; do not copy a live main database file and assume it is a complete backup.
Run retention does not authorize deleting unresolved push evidence or source-bearing backups.

Checkout eviction skips active leases, removes idle pooled checkouts by age/capacity, and
reaps abandoned private run checkouts at startup and after their configured age. OS-backed
private-checkout locks prevent another local process deleting a held checkout; they do not
provide distributed PR coordination. Failed cleanup is left for a later sweep.

## Cross-repository cache

Before enabling `CrossRepository:Enabled`, confirm that every repository readable by the service
identity may be cached on this host and sent as supporting context to the configured model provider.
This permission scope is organization-wide, not limited to `Ado:Project`, PR discovery filters,
active PRs or Resolve creator allowlists. Prefer a dedicated, least-privilege service identity.

Initial synchronization runs in the background. Every hour the worker rediscovers repositories,
checks default-branch heads, and downloads changed versions sequentially through the existing Git
scheduler. Incomplete inventories preserve previously known entries as stale rather than assuming
their access was revoked. Explicit denial or omission from a complete inventory disables cached
access; it does not authorize deleting source-bearing backups or retained Git history.

The `external_repo_list` agent tool reports readiness and freshness; synchronization/cleanup
failures also produce credential-free log warnings. A completed pass is not proof every repository
succeeded. Actual disk-full errors preserve previously published snapshots as stale. There is no
cache size limit, stale-age cutoff or latest-copy eviction. Monitor free space on the work volume;
ordinary checkout eviction cannot reclaim this cache or its mirrors.

Snapshots are published only after clone/fetch/checkout finishes. Retired snapshots remain until
active tool calls release them. Cleanup failures are retried by subsequent passes; unreferenced
snapshot directories left by a process crash are also cleaned during a later successful inventory
pass. After restart, metadata is rebuilt through fresh discovery and snapshots are rematerialized
using the existing mirrors; stale access is not restored until a copy has synchronized in that
process. Run startup does not wait for this work.

To stop downloads and agent access, disable the feature and restart. Cached files are not erased
by disabling it. If removal is required, stop the service before deleting only its
`external-repositories` directory; do not delete the database, PR checkouts, or Resolve recovery
artifacts. External cache content is not a durable finding-evidence store or an agent transcript.

## Configure discovery

`POST /reviews/discover` sweeps active PRs across the configured organization and returns
new-work results plus a separate Resolve recovery list. It can enqueue work and post captured
Resolve announcements; it is not a read-only inventory endpoint. Dashboard reads do not invoke it.

Normal-review filters include draft, target branch, creator, linked work items,
already-reviewed head, failure backoff, enqueue cap, existing PR claim, and queue capacity.
The per-run gate remains authoritative after enqueue. `Discovery:Creators` matches creator
ID or name; scheduled sweeps require a nonempty allowlist unless `AllowAllCreators=true`
explicitly authorizes every author, including external contributors. Resolve uses its own
immutable-ID policy, independently.

Omitted `SweepInterval` disables the background worker, but the shipped TOML explicitly sets
15 minutes. An environment override can set `Discovery__SweepInterval=01:00:00` for hourly
sweeps. To disable periodic discovery, remove/unset the interval from every effective source;
omitting it in a higher-priority file alone does not remove the base value.

Optional warmup prefetches accepted heads into mirrors before runs need them. It is best-effort,
with bounded per-sweep count and concurrency. Measure `reviewforge.discovery.warmup.total` and
checkout-acquisition `warmed` tags before treating it as a latency improvement.
See [discovery defaults](configuration.md#discovery-api-and-historical-cleanup).

Recovery runs before new-work eligibility filters. Inspect `resolvePushRecoveries` even when
`enqueued` is empty. Follow the [uncertain-push runbook](resolution.md#recover-an-uncertain-push)
for `busy`, `failed`, or `unresolved` outcomes.

## Queue capacity and restart recovery

The durable SQLite queue has fixed capacity 100; full submissions return HTTP 503. Workers
use `Host:WorkerCount`; provider HTTP concurrency is independently governed across both model
tiers. The shipped file pins worker/Git concurrency to 4. Defaults and timeout semantics are
in [configuration](configuration.md#provider-and-capacity).

Queue leases expire after ten minutes. Each dequeue has a unique attempt token; a stale
attempt cannot renew or acknowledge its successor. Lease rejection, exceptions, or expiry
fence subsequent external writes. Calls already sent can still complete, so confirmed outcomes
use independent bounded persistence. Fencing is not blanket exactly-once publication.

On reclaim, an independent finalized-execution marker plus a terminal durable run permits
acknowledgment without pipeline execution. Legacy finalized-profile markers remain recognized.
This rule does not depend on diagnostic content or expiry. Otherwise the request starts from
the beginning, not its last recorded stage. Reclaim-preflight read errors preserve history
and leave the request unacknowledged. A consumer fault cancels/awaits sibling consumers and
fails the hosted worker rather than silently reducing capacity.

Live progress and gate-skipped attempts are transient. Stale persisted shells can be reaped
as failures after `Host:StaleShellMinutes`. Once a terminal result and completion marker are
committed, a late lease/finalizer error cannot downgrade them. Status reads fall back from the
bounded tracker to queued/stored rows. Execution journals aid investigation, not resumption.
Dashboard sessions are invalidated on restart; [session security](dashboard.md#login-and-session-security)
explains the fixed eight-hour limit.

## Monitor a run

- Traces use `ActivitySource` `ReviewForge`: `review.run` with nested `stage.*` spans;
  discovery-enqueued runs link to `discovery.sweep`.
- Metrics use `Meter` `ReviewForge`: run/stage lifecycle, queue depth/rejections, claims,
  LLM tokens and governor waits/timeouts, findings, ADO requests, discovery, enrichment,
  checkout acquisition/reuse, and eviction.
- Structured logs carry `RunId`, `PrId`, `Org`, `Project`, `RepositoryId`, `HeadSha`, and
  `Stage`. Filter by `RunId` and `Stage` when diagnosing a run.

For bounded stage diagnostics, set `Logging__LogLevel__ReviewForge.Core.Pipeline.Stages=Debug`
for review stages or `Logging__LogLevel__ReviewForge.Core.Resolve.Stages=Debug` for Resolve.
Keep Information normally. These events contain decisions, counts, IDs, and checkpoints,
not prompts, source, comment bodies, clone URLs, or credentials. File paths and PR metadata
can still be sensitive; restrict access and retention.

The dashboard shows stage timing and provider-reported token usage, not conversation
transcripts. No repository-owned telemetry dashboards or searches are shipped. Configure
queries in your OTLP backend. Diagnostic availability must not control execution finalization.

### Export telemetry

Aspire injects exporter settings during local development. Compose exports nothing unless
configured. Its optional local telemetry sink can be started with:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://dashboard:18889 docker compose --profile observability up -d
```

The telemetry UI is at `http://localhost:18888`, separate from the HTTPS review dashboard.
The profile deliberately uses unauthenticated ingestion/UI on loopback; configure browser-token
authentication or an authenticated fronting proxy before shared/remote exposure.

For an external collector, set `OTEL_EXPORTER_OTLP_ENDPOINT`. The shipped Compose file forwards
only the common endpoint and protocol, not `OTEL_EXPORTER_OTLP_HEADERS` or per-signal variables.
An authenticated collector needs an explicit private Compose override forwarding the required
variables; exporting them on the host alone is insufficient. Supply secret values through the
environment, not committed YAML. Standalone Service deployments can consume the standard
`OTEL_EXPORTER_OTLP_*` environment variables directly. Do not hardcode a collector endpoint.

Before release, verify CI coverage on Ubuntu/Windows, staging log volume, telemetry arrival,
and a synthetic failure located by run/stage. Follow the [deployment validation checklist](dashboard.md#restart-and-release-limitations)
for real-browser, Azure DevOps paging/scale, TLS, and publication checks. No documentation example
is evidence that those checks passed.

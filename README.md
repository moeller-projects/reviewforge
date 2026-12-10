# reviewforge (.NET)

Automated PR review as a service: fetches pull-request context from Azure DevOps, reviews
the change with an agent (Microsoft Agent Framework), verifies linked work-item acceptance
criteria, triages existing threads, posts findings, and sets the reviewer vote.

## Architecture

```
src/
  ReviewForge.Core/           pure domain + pipeline + agent loop (no IO adapters)
    Domain/                   models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
    Analysis/                 DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
                              homoglyph analyzer, LineEditEngine, PathSafety
    Reasoning/                NativeReviewAgent, RepoReadTools, prompt preparation, RuleBook
    Templates/                shared embedded Scriban prompts and PR comments, ITextTemplateRenderer
    AutoFix/                  fixer registry + deterministic fixers, fix-pass prompt, applied-fix rows
    Workspaces/               RepoCheckoutPool facade with MirrorManager, CheckoutLeaseStore,
                              CheckoutSizeCache, CheckoutEvictionPolicy, and eviction executor
    Pipeline/                 ReviewPipeline + stages, CommentFormatter, telemetry
    Ports/                    IPullRequestSource, IFindingStore, IGitOps, IChatClientFactory,
                              IContextEnricher, IReviewQueue, IWorkspaceFs, IRunExecutionStore
  ReviewForge.Infrastructure/ adapters: Ado/ (ADO SDK + retry policy), Git/ (LibGit2Sharp + operation
                              scheduler), Codex/ (OAuth file, streaming client), Chat/ (OpenAI/Codex
                              clients + LLM governor), Persistence/ (SQLite via EF Core), Filesystem/
  ReviewForge.Service/        ASP.NET host: Endpoints, Queue/ (ReviewQueue+RunTracker, InFlightClaims),
                              Security/ (API-key filter), Logging/ (per-run JSONL), hosted workers
                              (ReviewWorker, DiscoverySweepWorker, CheckoutEvictionWorker,
                              ShellReaperService), Pipelines/ (AgentFactory, ReviewPipelineBuilder,
                              StageCatalog), OpenTelemetry
  ReviewForge.AppHost/        Aspire orchestration for the dev loop (dashboard + OTLP injection)
  ReviewForge.Cli/            thin client for the service (submit / status)
tests/
  ReviewForge.Testing/        shared fakes + ScriptedChatClient
  ReviewForge.{Core,Infrastructure,Service}.Tests/
  ReviewForge.Architecture.Tests/  assembly-boundary tests (deliberately no coverlet gate)
```

## The review pipeline

14 stages (plus optional finding verification) run in the injected list order; stage numbering is rebased to clean integers
(fractional numbers retired). Every stage is a class in `Core/Pipeline/Stages/` and a
failed stage fails the run.

| #  | Stage              | What it does                                                                                                                                                                                                                                |
|----|--------------------|---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------|
| 1  | fetch-pr-context   | PR metadata, linked work items (acceptance criteria, bug repro/system info, all non-deleted comments with timestamps), changed files, threads, PAT identity, prior run                                                                                                        |
| 2  | review-gate        | skips drafts and "same head, no new human comments" — graceful early exit                                                                                                                                                                   |
| 3  | prepare-repository | clone/reuse checkout, checkout head, unified diff → DiffIndex                                                                                                                                                                               |
| 4  | classify-run       | re-fetches threads (new comments?), full vs follow-up, pending human replies                                                                                                                                                                |
| 5  | enrich-context     | optional code-review-graph payload into the context store (fail-safe)                                                                                                                                                                       |
| 6  | execute-reasoning  | agent loop: repo read tools + record_finding/record_uncertainty/task_done, sliding-window compaction, iteration cap, findings streamed to per-run `findings/{runId}.jsonl` files                                                            |
| 7  | validate-findings  | re-anchors via snippet (AnchorResolver); rejects missing anchors and findings outside changed lines; weak snippets are downgraded to general comments                                                                                       |
| 8  | compare-findings   | bounded fast-tier comparison against fresh Active/Pending discussions from any reviewer; clear duplicates stay visible but receive no repeated finding comment or automatic fix |
| 9  | auto-fix-findings  | fixes (off by default): deterministic rule fixers + author-commanded `/fixit` passes; published as suggestions (default) or committed by stage 11 (`AutoFix:PublishMode=CommitOnHead`)                                                     |
| 10 | begin-run          | persists the in-flight run shell (run row + finding keys, `Success=false`) so an interrupted run stays visible and later stages backfill durable rows; finalized by PersistRunStage or the startup ShellReaperService                       |
| 11 | commit-fixes       | CommitOnHead only (no-op otherwise): commits the materialized fixes in the run's private checkout, pushes fast-forward-only to the PR source branch (claim check + head pin + server-side CAS), persists pushed_fixes rows before any reply |
| 12 | triage-threads     | answers/resolves/reopens threads per agent decision, auto-resolves vanished findings, flags unanswered threads                                                                                                                              |
| 13 | publish-findings   | inline or general comments, summary comment with AC verdicts, reviewer vote **-5 (waiting for author)** when findings/AC-unmet/unanswered exist; clean runs get `Review:CleanRunVote` (default NoResponse)                                  |
| 14 | persist-run        | finalizes the run row (Success, CompletedAt); skipped runs are never persisted                                                                                                                                                              |

`ReviewContext` stores stage outputs in typed groups: `Fetch`, `Repository`, `Classification`, `Reasoning`, `Validation`, `AutoFix`, `Triage`, and `Published`. Resolve runs additionally initialize `Resolve`; review runs leave it null. Repository preparation owns its overlapping thread-refresh and enrichment work, canceling and observing those tasks when the context is disposed.

`enqueue_review_draft` runs through validation, required finding verification and discussion comparison, then persists only findings from that draft. It omits autofix, commit, triage, and publication. Draft findings remain separate from ordinary review
dedupe history. Verification must be enabled with `VerifyFindings:Enabled=true`; draft runs fail if the configured finding cap, prompt budget, unavailable evidence, verifier failure, abstention, or missing verdict prevents complete verification. Ordinary review retains the verifier's
fail-open behavior. Use `get_review_findings(runId)` to inspect results and `publish_review_findings(runId, findingIds?)` to explicitly post all or selected findings. Publication is rejected if the PR head differs from the reviewed head; retries
reconcile findings already posted. Both MCP and dashboard publication repeat comparison against fresh discussions before the first write.

### Duplicate discussion comparison

`compare-findings` runs after finding verification when enabled, otherwise immediately after validation.
It uses a direct fast-tier chat client without repository tools. A **Duplicate** means the same underlying
defect is already discussed without materially new evidence or impact; similar wording or location alone
is insufficient. Matching dedupe keys are correlation hints, not proof of coverage. **Uncertain** matches
remain publishable. Fixed/Closed discussions cannot suppress findings.

New information for an existing ReviewForge-owned open thread is posted as an update with its reviewed
location; human threads are never update targets. Suggestion fixes use a fresh thread anchored at the fix
range rather than inheriting an older thread's range. Publication retries reconcile the actual marked bot
comment, not merely the existence of an older thread with the same key.

Assessments retain matching thread IDs, a reason and check time in existing finding metadata, separately
from verification and human approval. Ordinary-review duplicates remain observations rather than permanent
known-key rows; drafts retain them for fresh publication-time assessment. A later check can clear suppression
when the covering discussion closes. Matching bot threads are protected from triage closure, and comparison
never advances the processed-comment watermark. Explicit author `/fixit` commands are unchanged.

Comparison is bounded to 100 findings, 64,000 characters per prompt and 120 seconds overall. Oversized input,
invalid responses and provider failures stop the run or publication visibly rather than omitting discussions
or silently posting unchecked findings. Completed drafts also offer **Compare with current threads**:
it refreshes comparison metadata for eligible unpublished findings without approval or PR-host writes.
Unknown publication intents must be reconciled first. Publication always repeats the check; there are no duplicate overrides.

## Run it

```bash
export REVIEWFORGE_ADO_PAT=...            # ADO personal access token (never in config files)
# docker compose additionally requires ADO_ORG_URL and ADO_PROJECT (no internal defaults).
export REVIEWFORGE_API_KEYS=...           # comma-separated API keys for review and resolution endpoints
# provider openai-codex: ~/.codex/auth.json must exist (OAuth, auto-refresh + atomic persist).
#   auth.json holds a long-lived refresh token; keep the directory owner-only:
#     chmod 700 ~/.codex && chmod 600 ~/.codex/auth.json
#   (the service tightens the file to 0600 on every persist and load, but the
#   directory mode is yours to set). Production: prefer a dedicated service
#   account over a developer's personal ~/.codex.
# provider openai:       export OPENAI_API_KEY=...

dotnet dev-certs https --trust                       # local development certificate
dotnet run --project src/ReviewForge.Service          # serves https://localhost:9090

dotnet src/ReviewForge.Cli/bin/Debug/net11.0/reviewforge.dll submit \
  --org my-org --project my-project --repo my-repo --pr 1234 --api-key ...
dotnet src/ReviewForge.Cli/bin/Debug/net11.0/reviewforge.dll status --run-id <guid> --api-key ...
```

Endpoints (API clients use `X-Api-Key`; keys are configured via the
`REVIEWFORGE_API_KEYS` environment variable, comma- or semicolon-separated for rotation).
A valid dashboard session is also accepted by the dashboard, history, run-status,
run-details, decision-history, draft-capability, and model-call GET endpoints, and by
review/draft submission, finding-decision (single/batch), publication, and reconciliation
POST endpoints. Every session-authenticated POST requires antiforgery validation.
Discovery, resolution submission, and MCP remain API-key-only. See
[dashboard API and antiforgery reference](docs/dashboard.md#api-and-antiforgery-reference).

Endpoints:
`POST /reviews` → 202 `{runId, statusUrl}`, 400 on validation errors, 401 without a valid
key, 409 when a review for the same PR is already in flight (the conflicting run id is in
the body), 429 over the submit limit (`Api:SubmitPermitLimit` per `Api:SubmitWindowSeconds`,
default 10/60s), 503 when the bounded queue is full ·
`GET /reviews/{runId}` (status: the bounded in-memory tracker first, then queued-row and
store read-through — with `Persistence:QueueMode=Sqlite` queued and finalized runs stay
visible across host restarts; with the default `Memory` mode in-flight status is lost on
restart) · `POST /resolutions` (opt-in autonomous comment resolution) · `POST /reviews/discover` ·
`GET /health` (store-backed, unauthenticated) · `GET /alive` (liveness, unauthenticated). Rate limiting runs before API-key auth (auth is
an endpoint filter, the limiter is middleware), so rejected requests still consume rate
budget. The limiter always partitions by remote IP — never by the presented `X-Api-Key`,
which is unauthenticated input and would give each key guess a fresh permit budget. Deploying
behind a reverse proxy without trusted forwarded-header processing makes every client share
the proxy's single partition. This host does not configure forwarded-header trust; see the
[dashboard HTTPS deployment limitations](docs/dashboard.md#https-and-deployment).

The same submission/status logic is exposed as an MCP server (Streamable HTTP) at `/mcp` for
agent-chat clients, with the same `X-Api-Key` auth and the status rate-limit policy (every
JSON-RPC message is a POST, so the submit budget would strangle a session). Tools:
`enqueue_review(org, project, repositoryId, prId)` → `{accepted, runId, statusUrl, error}`
(conflicts and a full queue are reported, never retried internally),
`enqueue_review_draft(org, project, repositoryId, prId)` → the same submission result for a read-only draft with verification (requires `VerifyFindings:Enabled=true`),
`get_review_findings(runId)` → validated findings (including unverified findings), stable `findingId` values, and `verification` / `verificationExplanation` metadata (`null` when unavailable for legacy runs),
`publish_review_findings(runId, findingIds?)` → explicit publication result; omit `findingIds` to publish all eligible findings. Unverified findings require a current-head human approval; publish-all skips them until approved,
`get_review_status(runId)` → the run status or null, and `list_open_prs(project?, repositoryId?,
maxResults=100)` → open PRs in the org with title/author/draft/branch fields (bounded — when
`truncated` is true, narrow the filters), so an agent can call `enqueue_review` or
`enqueue_review_draft` per pick. Point an MCP client at `https://localhost:9090/mcp` with
the `X-Api-Key` header set — or, for clients that cannot set headers, pass the key as the
`api_key` query parameter (`/mcp` only; the header is preferred because query strings appear
in request logs).

## PR review dashboard

Open `https://localhost:9090/` and sign in with an environment-configured API key.
The dashboard at `/dashboard` prioritizes runs needing attention, grouped by PR, observed
revision chronology, and newest run. **New review** at `/dashboard/start` offers equally visible
Draft (default) and Normal modes. Draft reviews require `VerifyFindings:Enabled=true`; manual
drafts can inspect draft PRs and already-reviewed heads without changing automatic gates.
Normal enqueue requires confirmation, can publish/apply configured authorized fixes, and keeps
ordinary draft-PR and same-head gates. Neither enqueue action sets `forceReview`.

At `/dashboard/runs/{runId}`, use the findings board and modal details to approve/reject/defer.
Pending-column bulk approval/rejection freezes matching IDs and versions; rejection supports a
shared reason. **Post approved to Azure DevOps** separately confirms all eligible approved findings
in the run, ignoring board filters, and shows exclusions. Unknown outcomes require reconciliation,
not blind retries. **Summary** provides a readable conclusion and captured provenance; **Execution**
shows stage timing, tokens and a page-only token-cost calculator. Load OpenAI prices from models.dev,
select a model to prefill rates, or enter rates manually. The selected model and catalog are remembered
per browser across service restarts; no prices or estimates are stored with runs or affect execution.
Mixed models/cache discounts are not accounted for; these are approximate API-equivalent values,
not subscription charges. No transcripts or detailed call profiling are restored. Searchable scoped commands use Ctrl/Cmd+K; opt-in J/K, A/R/D and N shortcuts respect
modals and typing (N opens New review, not publication).

Deep investigation and confidence assessment are deferred. This is separate from the
Aspire telemetry dashboard. Service, CLI, MCP and browser share the HTTPS origin;
Compose requires runtime-mounted TLS material as described in the setup guide below.
Sessions have a fixed eight-hour maximum and are invalidated on service restart; the
dashboard currently supports a single service instance.

See [dashboard operation, API, and deployment](docs/dashboard.md) for HTTPS setup,
authentication/antiforgery boundaries, summary semantics, freshness, restart behavior,
and outstanding release-validation requirements.

`POST /reviews` additionally accepts optional `"forceReview": true` (default `false`).
It bypasses only same-head suppression for an ordinary manual review; draft PRs still skip
and all claim, authorization, and publication safeguards remain. Only the dashboard's
separate, confirmed **Same-head rerun** action sets this flag; existing CLI/MCP/discovery
defaults are unchanged. Draft and normal enqueue keep it false. The default read-only draft
mode does not publish automatically.

## Autonomous comment resolution

The separate resolve pipeline is disabled by default. Enable it with `Resolve:Enabled=true`
and configure `Resolve:AllowedAuthors` with immutable ADO creator IDs for discovery and
`/resolve` command runs; startup rejects an enabled pipeline with an empty author allowlist.
With `Resolve:RequireCommand=true`, only active threads whose latest human comment is a
creator-authored `/resolve` command are collected and triaged; the text after `/resolve`
becomes the request. Plain comments do not trigger or enter those runs.
An authenticated manual `POST /resolutions` bypasses the creator allowlist and comment
watermark, but still rejects drafts, competes for the same PR claim, and respects
`RequireCommand` filtering when enabled.

Resolve runs collect human comments and triage them with a read-only agent pass. Only
anchored, authorized, changed-file requests pass to a bounded edit pass in a private
checkout. Optional `Resolve:VerifyCommand` runs on the host as argv (never through a shell).
Commits are pushed only while the PR claim is held and the remote branch still matches the
reviewed head. The bot replies with per-thread outcomes; human threads remain open unless
`Resolve:SetFixedStatus=true`.
Resolve stages likewise follow their injected list order; fractional stage numbering is retired.

`VerifyCommand` is configured by the operator but executes against PR-controlled checkout
content with the service account's host permissions and inherited environment. It is not
a sandbox: isolate the service identity and do not expose secrets to verification commands.

| Stage | Behavior |
|---|---|
| gate | draft, author allowlist, watermark, and requested-head checks |
| prepare / collect | acquire a private checkout and refresh eligible human comments |
| triage / plan | read-only evidence review; enforce commenter, anchor, manifest, and run budgets |
| apply / verify | edit only planned files; optionally run the configured argv command |
| commit / push | commit by configured granularity; require claim, head pin, and fast-forward CAS |
| reply / persist | persist outcomes before replies; deduplicate retries; keep human threads open by default |

For a triage-only rollout, set `Resolve:MaxWritableFiles=0`; no fix can enter the writable
set. Enable writes only after reviewing triage and evidence-downgrade metrics.

```json
"Resolve": {
  "Enabled": false,
  "AllowedAuthors": [],
  "AllowedCommenters": [],
  "MaxThreadsPerRun": 10,
  "MaxWritableFiles": 8,
  "FixPassMaxIterations": 8,
  "CommitGranularity": "PerThread",
  "SetFixedStatus": false,
  "VerifyCommand": null,
  "VerifyTimeoutSeconds": 600,
  "DiscoveryEnabled": false,
  "RequireCommand": false,
  "TriageBatchSize": 20
}
```

`AllowedCommenters` limits who may drive edits; empty means PR creator only. With
`Resolve:RequireCommand=false`, other eligible human comments can still be triaged and
answered. `/resolve` on an active PR thread queues an author-commanded resolve run.
Discovery-triggered runs require `Resolve:DiscoveryEnabled=true` and comments newer than
the last completed resolve watermark. With `Resolve:RequireCommand=true`, discovery enqueues
only `/resolve` commands or deferred retries; deferred retries still require discovery to be
enabled and clear the run watermark so the thread is collected again.
Both resolution and review runs share the per-PR claim, so they cannot write concurrently.

## Dev loop: Aspire vs Docker Compose

**Local dev — Aspire dashboard.** `aspire run` (or `dotnet run --project src/ReviewForge.AppHost`)
starts the service with a live dashboard for traces, metrics, and logs. Set the three secret
parameters first:

```bash
cd src/ReviewForge.AppHost
dotnet user-secrets set "Parameters:ado-pat" "<ado-pat>"
dotnet user-secrets set "Parameters:openai-api-key" "<openai-key>"
dotnet user-secrets set "Parameters:api-key" "<reviewforge-api-key>"
```

The telemetry dashboard URL is printed on startup; the ReviewForge service uses
`https://localhost:9090` directly (do not run another Service instance on that port).
Trust the development certificate before starting Aspire. `WorkDir` is the system temp dir
(`Path.GetTempPath()/reviewforge`). Aspire injects the
`OTEL_EXPORTER_OTLP_*` variables automatically, so no OTLP endpoint is ever hardcoded.

**Production — Docker Compose.** Configure the runtime PFX, public CA PEM and certificate
password first; see [TLS setup](docs/dashboard.md#https-and-deployment). Then
`docker compose up -d` serves HTTPS on port 9090 with no telemetry export by default.
To add the standalone Aspire dashboard as an opt-in sink:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://dashboard:18889 docker compose --profile observability up -d
# UI: http://localhost:18888 (localhost-bound; front with an authenticated proxy for remote access)
```

To ship telemetry to a real backend instead, set `OTEL_EXPORTER_OTLP_ENDPOINT` (+ `_HEADERS`)
in the host environment and skip the profile. The dashboard profile is a documented option,
not the default: its UI is unauthenticated unless fronted, and it ingests all telemetry
including scoped log properties.

## API docs (opt-in)

Off by default (the API schema must not be published unless explicitly enabled). Set
`ApiDocs:Enabled=true` to expose — startup then warns unless `Api:Keys`/`REVIEWFORGE_API_KEYS`
are configured, because the docs describe the `/reviews*` surface:

- `GET /openapi/v1.json` — OpenAPI 3.x document (title/version/description from `ApiDocs:Title`/`ApiDocs:Version`).
- `GET /scalar/v1` — Scalar reference UI.

## Configuration

`src/ReviewForge.Service/config.toml` — typed options with DataAnnotations validation,
fail-fast at startup. `config.{Environment}.toml` can override environment-specific
settings and reloads on change. Environment variables and command-line arguments take
precedence. This is a breaking migration from `ReviewForge:*` / `ReviewForge__*`; update
deployed configuration to the `Review`, `Workspace`, `Persistence`, `Git`, and `Host` sections.

SQLite schema upgrades use EF Core migrations, explicitly awaited before workers and HTTP
traffic start. The next deployment requires a fresh database; legacy adoption is not supported.
Runtime and EF tooling share configuration and database-path resolution. See
[SQLite migrations](docs/database-migrations.md) for tooling, backups and lock recovery.

- `Review:ReasoningEffort` — reasoning effort for the review agent (`None`, `Low`,
  `Medium`, `High`, `ExtraHigh`). Omit it (or leave unset) to keep the provider default. The
  Codex endpoint may ignore or restrict effort per model — verify against the deployed model.
- `Persistence:JournalMode` — `Wal` (default) or `Delete`. WAL lets readers proceed
  during writes and tolerates a power loss losing only the last transaction — safe for this
  dedupe/audit store. WAL requires POSIX advisory locks: keep `Persistence:StoreConnectionString` on a
  local disk (the shipped container volume is fine); on network filesystems use `Delete`.
- `Persistence:QueueMode` — `Memory` (default, in-memory channel) or `Sqlite` (durable rows on
  the store's database file). Sqlite mode survives host restarts: queued runs are re-claimed
  after the claim TTL, `GET /reviews/{runId}` reads through the queue row (`Queued`) and the
  store row (`Completed`/`Failed`), and expired claims are counted by
  `reviewforge.queue.reclaimed_total`. In-flight PR claims remain in-memory for now — a
  restarted run is re-acquired idempotently at dequeue. Recovery re-executes the request
  from the beginning; it does not resume a persisted stage. Live stage progress and skipped
  attempts are transient. Stale persisted run shells can be reaped as failures.
- `Review:Sharding` was removed (unused); large diffs use the `MaxDiffChars` truncation path.
- `Reasoning:FollowUpModel` — optional cheaper/faster model for the Fast tier: follow-up
  reviews and `/fixit` passes route to it; full reviews keep `Reasoning:Model`. Must carry
  the same provider routing prefix (`openai-codex:…` with `openai-codex:…`); mismatches fail
  startup validation. Unset (default) aliases the Fast tier to the full model — identical
  behavior, zero config. Token metrics carry a `model` tag, so per-tier cost splits out
  without new series.
- `Review:TrivialDiffSkipEnabled` — default true. Iterations whose post-exclusion diff
  adds zero reviewable lines (lockfile-only churn, deletions-only) with no open threads get
  a clean vote without an LLM call; counted by `reviewforge.reviews.trivial_total`. The
  deterministic homoglyph analyzer still runs. Set false to restore the always-run behavior.
- `Reasoning:MaxConcurrentRequests` / `Reasoning:GovernorAcquireTimeoutSeconds` — the
  process-wide LLM governor bounds concurrent provider HTTP requests (across both model
  tiers) so `WorkerCount × iterations` cannot burst the provider into 429s. Unset cap
  defaults to `Host:WorkerCount × 2`; an acquisition timeout fails the run with a
  visible `LlmGovernorTimeoutException` (counted by `reviewforge.llm.governor.timeout_total`).
  Watch `reviewforge.llm.governor.wait_ms` before tightening the cap.
- `Host:WorkerCount` — concurrent queue workers (validated 1–64; unset defaults to
  `processorCount/2` clamped to 2–8).
- `Review:CleanRunVote` — reviewer vote on clean runs (no findings, all AC met, no
  unanswered threads): `NoResponse` (default) | `Approved` | `ApprovedWithSuggestions` |
  `None` (leave the vote untouched).
- `Review:IncludeSuggestedFix` — default true. Set false (environment:
  `Review__IncludeSuggestedFix=false`) to omit the prose **Suggested fix** section from
  published inline/general findings, including draft publication. Stored findings and API
  responses retain suggestions; actual auto-fix suggestion blocks and commit replies are unchanged.
- `Host:StaleShellMinutes` — 10 by default. At startup, in-flight run shells
  (persisted by begin-run, never finalized — a crash between stages 9 and 13) older than
  this are reaped and finalized as failures so a crashed head can be re-reviewed after a
  bounded window.
- `Persistence:Retention:Days` / `MinRunsPerPr` — 30 / 5. Old store runs are pruned at the
  discovery-sweep tail (at most hourly); the latest completed run and the last
  `MinRunsPerPr` runs of a PR are always kept.
- `Git:MaxConcurrency` — dedicated LibGit2Sharp operation scheduler bound
  (unset defaults to `processorCount/2` clamped to 2–4).
- `Git:TargetedFetchEnabled` — default true; targeted/partial fetches into the
  shared mirror so prepare-repository skips full origin fetches.
- `Host:OtlpEnabled` — opt-in switch enabling OTLP export without an env endpoint;
  the standard `OTEL_EXPORTER_OTLP_*` variables alone also turn export on (per-signal
  variants included). Never hardcode an endpoint in configuration.
- `Review:GrepMaxMs` / `Review:GrepMaxLines` — aggregate wall-clock (default 10 s) and
  line (default 200k) budgets for one agent Grep call; the call aborts with a truncation
  marker when either is hit.
  Legacy `RepoReadTools:GrepMaxMs` / `GrepMaxLines` keys are ignored and trigger a
  one-release startup warning; migrate them to the `Review` keys.
- `Review:Enrichment:SymbolUsageEnabled` — enables symbol-usage context enrichment
  (default false); move the former `Enrichment:SymbolUsageEnabled` key here.
  `VerifyFindings` remains a separate option.
- Legacy `Review:Sharding` keys are ignored and trigger a one-release startup warning.
- Diff budgets: `Review:MaxDiffChars` (200k) / `MaxDiffCharsPerFile` (40k) and
  `MaxDiffBytes` (4 MiB) / `MaxDiffBytesPerFile` (256 KiB); oversized diffs are truncated
  with a marker. `Review:DiffExcludeGlobs` replaces the default exclusion set
  (lockfiles, generated code) when set.

## Auto-fix (off by default)

In the default **Suggestion** mode every fix ReviewForge produces is an ADO ` ```suggestion `
block the PR author applies with one click; the pipeline performs zero checkout writes and
the PAT keeps comment-only permissions. In **CommitOnHead** mode
(`AutoFix:PublishMode=CommitOnHead`) accepted fixes are committed in a run-scoped private
checkout and pushed fast-forward-only to the PR source branch (stage 11: claim re-check
immediately before push, remote-tip pin, server-side compare-and-swap — never a force-push).
CommitOnHead additionally requires the PAT to have **Contribute** on the target repos, and a
branch-policy rejection fails the run visibly (a configuration fact, not a transient error).
ReviewForge never rebases, never force-pushes, and never opens pull requests.

Two fix sources, gated by `AutoFix` configuration (env overrides use `AutoFix__…`):

- **Deterministic** — a validated finding whose rule has a registered, enabled fixer
  (v1: `homoglyph/mixed-script-identifier`, `homoglyph/confusable-keyword`,
  `bash.unquoted-vars`, `bash.set-e-missing`, `py.mutable-default-arg`,
  `docker.add-vs-copy`) gets a pure-C# proposal. Suggestion mode performs **zero checkout
  writes**; CommitOnHead materializes accepted fixes in a run-scoped private checkout.
- **Commanded** — the PR author replies `/fixit` on any thread (human, bot, or a
  ReviewForge finding). Only commands from the PR author, newer than the last completed
  run's comment watermark, on active file-anchored threads trigger a constrained agent
  fix pass: hash-anchored line edits, a one-file writable set, no shell, no findings
  tools. Suggestion-mode writes are reverted before the stage ends; CommitOnHead retains
  accepted edits only in its private checkout.

```json
"AutoFix": {
  "Enabled": false,                 // master switch; false = byte-identical pipeline
  "AllowedAuthors": [],             // immutable creator ids only (display names never match); empty = disabled
  "AllowedRuleIds": [],
  // rule ids intersected with the fixer registry
  "AllowAllRules": false,
  // true = allow every registered fixer; overrides AllowedRuleIds
  "PublishMode": "Suggestion",      // "Suggestion" (default) | "CommitOnHead"; StackedBranch remains reserved
  "CommitGranularity": "PerFix",    // CommitOnHead: "PerFix" = one commit per file (same-file fixes coalesce) | "Single" = one commit per run
  "CommitAuthorName": null,         // required when enabled in CommitOnHead mode
  "CommitAuthorEmail": null,        // required when enabled; also the loop-guard author reference
  "MaxFixesPerRun": 3,              // shared budget, deterministic fixes first
  "EnableThreadFixCommands": false, // the '/fixit' thread command
  "FixPassMaxIterations": 8         // iteration cap for one commanded fix pass
}
```
In Suggestion mode fixes are published as suggestions; human acceptance is the verification
step. In CommitOnHead mode the push is the run's point of no return: pushed-fix rows are
persisted before any reply, and a later run's publish stage reconciles missing
"Fixed in {sha}" replies after a crash. The bot's own commits never re-trigger automation:
discovery suppresses heads whose exact `ReviewForge-Run:` trailer and author email both match
(manual `POST /reviews` still reviews them).

Safety properties pinned by tests: fixed findings stay in the accepted set (their keys
stay current, so triage never auto-resolves their threads); commanded suggestion threads
carry no dedupe property (invisible to triage); only the PR author's last-comment
commands trigger; command replies are deduplicated against retry; every fix is labeled,
and AI-drafted fixes are marked as such.

## Findings verification (challenge stage, off by default)

`VerifyFindings` (env overrides use `VerifyFindings__…`) adds an adversarial stage between
validation and auto-fix: an independent Fast-tier verification agent starts with each accepted
finding, suggested fix and deterministic ±15-line anchor slice. It can read/search the checkout,
inspect PR file diffs and references, and read staged context to investigate cross-file claims.
Only read-only tools are registered: no shell, edits, finding recording or reviewer conversation
reuse. The fixed verification instructions are not affected by `Review:PromptOverridePath`.
Issue outcomes are `confirmed`, `rejected`, or `insufficient-context`; uncertainty is neither
confirmation nor disproof. Severity disagreement alone does not remove a valid defect.

Only complete claim/suggestion/code sections are submitted. Missing or unusable slices record
`Unverified` / `context-unavailable`; sections exceeding the context budget record `Unverified`
/ `prompt-budget`. Model abstention records `Unverified` / `insufficient-context`, with the
verifier's explanation stored separately. Original candidate observations remain intact.
Ordinary reviews retain skipped/abstained findings. Drafts complete with model abstentions.
Unverified findings can be published after explicit human approval for the reviewed head;
approval does not change their verification status. Publish-all skips unapproved unverified
findings. Rejected and failed verification outcomes remain blocked. Strict drafts still fail on preflight context/budget
limits, missing verdicts, malformed output or provider errors.
A preflight failure or an entirely skipped ordinary batch makes no verifier request.

For confirmed issues, an explicit rejected suggestion removes only that field from accepted
persistence/publication. Missing or unknown suggestion verdicts, and issue abstention, retain
the original suggestion. The verifier never invents replacement text or changes severity.
Ordinary provider failures retain existing fail-open behavior; strict drafts fail visibly.
The entire agent session shares chat-invocation, tool-call, token and wall-clock budgets. One malformed
JSON response may be repaired within the same session and budgets, not a second review run.
Token limits use provider-reported usage when available and conservative UTF-8 byte estimates
otherwise; a response exceeding reported usage limits fails before further tool dispatch.
Each request reserves estimated input plus bounded output before dispatch; failed requests
keep that reservation when consumption is unknown. SDK-hidden transient retries are disabled;
the shared agent retry layer owns retries so they count against verification budgets.
Codex's existing one-time credential refresh/resend after HTTP 401 is preserved: it can add
an HTTP attempt inside one chat invocation, but does not repeat an authenticated generation.
The configured character budget bounds starting finding context; fixed instructions and tool
schemas are additional. Repository reads retain the existing line caps and secret/path guards.
Stage diagnostics expose per-stage outcomes, timings and provider-reported token usage.

```json
"VerifyFindings": {
  "Enabled": false,       // master switch; false = byte-identical pipeline
  "MaxFindings": 20,      // highest-severity first; the rest pass unverified
  "ContextLines": 15,     // starting file context quoted around each anchor
  "MaxIterations": 25,    // chat invocations, including transient retries and format repair
  "MaxToolCalls": 12,     // aggregate repository/context calls
  "MaxTokens": 100000,    // aggregate input/output tokens or conservative estimates
  "TimeoutSeconds": 60,   // shared by the entire verification session
  "MaxPromptChars": 24000 // finding-context cap; complete sections only
}
```

The per-rule rejection counter (`reviewforge.findings.verifier_rejected_total`) records model
rejection decisions, not a measured false-positive rate. Deterministic `homoglyph/*` findings
and trivial-diff runs skip the verifier entirely.

### Finding likelihood

Whenever verification runs, the existing verifier call also assigns likelihood independently:

- `Expected`: normal input on an existing call path reaches the wrong outcome.
- `Plausible`: real but unusual input, timing or configuration can reach the wrong outcome.
- `Theoretical`: the failure mechanism is understood, but no reachable triggering path has been established.
- `Unknown`: no usable grade, including capped findings, deterministic rules, skipped or failed verification, and older stored findings.

Likelihood is informational and independent of severity. It does not change publication,
reviewer votes, thread triage, automatic-fix eligibility, or human decision defaults.
Existing validity requirements remain intact: missing reachability evidence requires
abstention, and effective controls can disprove a finding. Neither becomes a confirmed
finding merely by assigning `Theoretical`. A retained finding can therefore be
`Unverified / Theoretical` when only caller reachability is unproven. If the failure
mechanism itself is unclear, likelihood remains `Unknown`. `Expected` and `Plausible`
require confirmation; rejected findings receive no likelihood grade.

Ordinary PR finding comments show a likelihood label when known, without trigger text.
The dashboard shows severity, likelihood, and trigger evidence. Fix-specific comment
layouts remain unchanged. The counter `reviewforge.findings.likelihood` has `likelihood`
and `rule` tags for retained verdicts, including unverified/theoretical and unknown grades.
There is no separate likelihood switch, routing configuration, model call, or pipeline stage.

## Rulebook

Reviews use embedded general, performance, security, and language rule packs. Packs
activate from changed-file extensions, path patterns, or repository root marker files.
Set `Review:RuleSetsPath` to a directory of JSON packs to replace or extend embedded
packs. Repeated override files for the same pack are processed in filename order, with
later rules replacing earlier rules by ID; extension packs must use unique rule IDs.
Findings must use an active rule id. Use `general.other` for a verified issue that has no
more specific active rule.

The system prompt lists active pack names and versions, not individual rule IDs/titles.
Use `get_rulebook` with a listed pack name to retrieve its full rules, descriptions and
exclusions; omit the pack to retrieve all active packs. The PR reviewer rejects findings
from packs not yet retrieved in that review pass, including the catch-all rule's pack.
Unknown-rule errors direct the reviewer to pack lookup rather than exposing a rule index.
Repository reads may come first, and a clean review need not load every pack. This guard
establishes retrieval, not that the model interpreted or applied the rules correctly.

The default review prompt requires reading the selected rule's full description/exclusions,
code-backed consequences and effective-control checks, and impact-based severity. Descriptions
stay factual; remediation belongs only in the suggestion field. Secret suppression takes
precedence over verbatim snippets, and companion work is distinguished from missing in-scope behavior.
It requires the smallest safe fix, reuse of existing mechanisms, and evidence for new infrastructure or business limits. Optional hardening must not be
presented as required work; security and required data-integrity guarantees still apply.
Performance findings need supported workload evidence, documented limits, measurements, or
a concrete resource-exhaustion scenario, not merely a sufficiently large hypothetical input.
Custom `Review:PromptOverridePath` files replace the default prompt and must carry their own policy.
The pack manifest and retrieval guard still apply to custom prompts and rule-pack overrides.

Policy evaluation examples:

- Complete catalog snapshot with unknown supported scale: record a scale uncertainty, not
  a mandatory export budget or chunked protocol.
- Committed write followed by a fallible enqueue, with unspecified delivery guarantees:
  retain a verified failure-boundary issue without mandating an outbox and relay.
- Explicit no-loss delivery requirement with a demonstrated loss path: durable notification
  persistence can be necessary; prefer existing framework support.
- Lookup already limited to 20 results: moving `Take(20)` before database materialization
  is a proportional local correction.

Tests cover prompt content and scripted verifier decisions, including independent suggestion
omission. These examples still need live-model evaluation to assess actual review quality.
See [the prompt-policy audit](docs/review-prompt-audit.md) for the original risks and remediation
mapping, and [the evaluation guide](docs/review-policy-evaluation.md) for synthetic counterexamples,
primary-source references and the remaining live-model quality checks.

## Org-wide discovery

`POST /reviews/discover` sweeps every active pull request across all org projects/repositories,
filters them, and enqueues the interesting ones (up to `Discovery:MaxEnqueuesPerSweep`). The
200 response is a `DiscoveryReport`:

```json
{
  "candidates": 5,
  "interesting": 2,
  "enqueued": [{ "org": "...", "project": "...", "repositoryId": "...", "prId": 1 }],
  "skipped": [{ "pr": { "org": "...", "...": "..." }, "reason": "draft" }]
}
```

`Discovery` options: `TargetBranches` (default `["main","develop"]`, case-insensitive on branch
short name), `Creators` (matches creator id or name; a **required allowlist** when
`SweepInterval` is set — startup fails fast with an empty list unless
`AllowAllCreators=true` explicitly opts into reviewing PRs from any author, external
contributors included), `MaxEnqueuesPerSweep` (default 20), `MaxDegreeOfParallelism`
(default 4, validated 1–16), `SweepInterval` (a `hh:mm:ss` interval; unset/null disables
the background sweep worker; checked-in base config enables a 15-minute interval in all
environments unless overridden, with `AllowAllCreators=false` and a placeholder creator ID.
No Production override is shipped — configure the creator allowlist and inspect effective
environment overrides before deployment), `FailureBackoffBase` (default 30 min) / `FailureBackoffMax`
(default 8 h) — a head whose recent runs keep failing is skipped until a doubling backoff
elapses, and `WarmupEnabled` (default false) — when on, each accepted enqueue pre-fetches
its head commits into the shared git mirror (`WarmupMaxPerSweep` = 5 per sweep,
`WarmupConcurrency` = 2) so the run's prepare-repository stage skips the origin fetch;
warmups are best-effort (failures are logged and counted by
`reviewforge.discovery.warmup.total`) and acquire durations are tagged with `warmed` so the
win is measurable. Skip reasons are checked in order: draft, target branch, creator, no
linked work items, already-reviewed head, head failing (backoff), enqueue cap, review
already in flight, and queue full. The per-run review gate remains the final dedupe net — a
sweep enqueue is only a candidate; the gate decides whether a run actually proceeds.

## Runtime concurrency and checkout storage

`Host:WorkerCount` controls the number of concurrent queue workers (default
`processorCount/2` clamped to 2–8). The ingest queue has a fixed capacity of 100; a full
queue rejects submissions immediately with HTTP 503 (and discovery records a `queue full`
skip). Queue depth is exported as `reviewforge.queue.depth`, and rejected enqueues as
`reviewforge.queue.rejected_total`. Each review holds its per-head checkout lease until the
run finishes. `Workspace:Checkout` controls idle checkout eviction: `Enabled`, `MaxAge`,
`MaxCheckoutsPerRepo`, `SweepInterval`, and `PrivateMaxAgeMinutes` (default 60). Pooled
head checkouts are evicted by age/capacity but never mirrors; private run checkouts are
reaped at startup if left by a crash and periodically after the configured age. Both paths
skip checkouts currently held by a review.
Private checkout locks are OS-backed files under `Workspace:WorkDir/locks`, so startup
recovery and eviction cannot delete a run checkout held by another local ReviewForge process.
Deletion removes read-only attributes and retries brief Windows sharing violations before
leaving a failed cleanup for the next sweep.

## Organization context (off by default)

Organization context gives review and review-draft agents two optional tools:
`search_org_code` searches other repositories, and `read_org_file` reads a hit at the
run's pinned default-branch commit. This can establish contract formats or locate API
consumers. Findings still belong only on this PR's changed lines. Resolve, auto-fix and
verification passes never receive these tools, and no comments are posted to other repos.

The existing `REVIEWFORGE_ADO_PAT` determines visibility: every readable project and
repository is considered, except disabled repositories, configured exclusions, repositories
without a default branch, and repositories above the size limit. A partial catalog never
authorizes tree deletion. Failed refreshes retain their prior pin as stale evidence; failed
removals disable evidence even if the physical tree cannot be deleted.

### Configuration reference

Configure `[OrgContext]` in `config.toml` or use environment overrides such as
`OrgContext__Enabled=true`. Settings are validated at startup.

| Setting | Default | Limits / meaning |
| --- | --- | --- |
| `Enabled` | `false` | Sync and startup probe; when false, no worker activity, org tools or prompt changes |
| `ToolsEnabled` | `false` | Requires `Enabled`; expose tools after the initial sync |
| `SyncInterval` | `00:30:00` | 5 minutes–24 hours |
| `SyncConcurrency` | `2` | 1–8 repositories |
| `ExcludeProjects` | `[]` | Case-insensitive project names |
| `ExcludeRepositories` | `[]` | Case-insensitive repository IDs or `project/repo` |
| `MaxRepositorySizeMb` | `2048` | Positive size cap; unknown sizes are eligible |
| `RipgrepPath` | `rg` | Executable name or absolute path; missing/failing executable fails startup when enabled |
| `SearchTimeoutSeconds` | `10` | 1–60 |
| `MaxHitsPerSearch` | `100` | 1–500 |
| `MaxSearchesPerRun` | `20` | 1–100 |
| `MaxReadsPerRun` | `40` | 1–200 |
| `MaxFileBytes` | `1048576` | Positive file-size cap |
| `ExcludeGlobs` | `bin/`, `obj/`, `node_modules/`, `dist/`, `*.min.js`, `*.lock`, `*.designer.cs`, `*.g.cs` | Additional search exclusions; mandatory credential exclusions always apply last |

### Storage and evidence limits

Under `Workspace:WorkDir`, existing shared bare mirrors stay in `mirror/` with the checkout
pool's encoded repository keys. Organization search adds `org/manifest.json` (atomic
replacement) and `org/trees/{repositoryId}/` (one search-only working tree per repository).
Checkout eviction never removes `org/` or mirrors. Disk use is approximately **mirrors plus
the working trees of all synced repositories**; use `MaxRepositorySizeMb` and
`ExcludeRepositories` to bound it. The first sync of a large organization can take hours.

The host invokes ripgrep without a shell, with fixed switches and bounded output/time.
JSON lines avoid ambiguous Windows drives, colons and newlines in filenames. Candidate
lines are verified against the pinned mirror commit before display; results that moved
since the snapshot are dropped. A moving tree can reduce recall but cannot substitute
newer content as pinned evidence. Search output is capped at 64 KiB, previews at 300
characters; read tools enforce file and line budgets. Runtime tool failures return explicit
errors and increment counters; there is no fallback search engine.

Default-branch heads are **not necessarily deployed code**. Search and read responses say
so; cite evidence as `org:project/repo:path:line`. Treat repository content as untrusted,
not instructions. Responses use the same sanitization and PR-supplied delimiters as review
context. Secret-path denial applies both to search and pinned reads, including symlinks and
submodules. These rules cannot detect a secret embedded in an otherwise allowed source
file: restrict PAT permissions, host access, storage access and model-provider data handling
accordingly. Budget storage for this additional copy of every included repository; do not
mount organization trees or mirrors as publicly served files.

Run diagnostics store manifest version/time, counts and repository names only, never queries
or source text. The review summary and dashboard show usage and cited repository names.
When enabled, `/health` includes organization manifest age and synced/stale counts, but stale
or missing optional evidence does not make readiness fail.

### Metrics reference

| Metric | Tags |
| --- | --- |
| `reviewforge.org.repos` | `state` |
| `reviewforge.org.sync.repos` | `action`, `outcome` |
| `reviewforge.org.sync.duration` | — (seconds) |
| `reviewforge.org.search.calls` | `outcome`: `ok`, `truncated`, `error`, `budget` |
| `reviewforge.org.search.hits_dropped_changed` | — |
| `reviewforge.org.read.calls` | `outcome` |

### Rollout checklist

1. Set `OrgContext__Enabled=true`, leave `OrgContext__ToolsEnabled=false`, restart, and let
   the first full sync finish. Inspect `reviewforge.org.repos`, `/health`, and disk usage.
2. Set `OrgContext__ToolsEnabled=true`, restart, and run review drafts on shared-contract
   PRs. Check that citations match pinned files and that findings stay on this PR's diff.
3. Enable ordinary use only after reviewing draft results. Watch searches/run, token cost,
   stale repositories and dropped-as-changed counts. Disable `ToolsEnabled` to stop exposing
   tools while keeping sync warm; disable `Enabled` as well to stop sync and probing.

## Observability model

Signals and where they land:

- **Traces** — `ActivitySource` `ReviewForge` (a `review.run` span with nested `stage.*`
  spans; discovery-enqueued runs link back to the `discovery.sweep` span).
- **Metrics** — `Meter` `ReviewForge`: run lifecycle (`reviewforge.reviews.*`), stage
  latency (`reviewforge.stage.duration_ms`), queue gauges/rejections, claims, LLM tokens,
  agent iterations / `task_done` misses, findings accepted/rejected/posted, ADO latency /
  failures, discovery sweeps, enrichment failures, checkout evictions.
- **Logs** — structured, with per-run scope properties `RunId`/`PrId`/`Org`/`Project`/
  `RepositoryId`/`HeadSha`/`Stage` (OBS-2); the OTLP log exporter is env-driven like the
  other signals (`OTEL_EXPORTER_OTLP_LOGS_ENDPOINT` or the common endpoint).
  Per-run correlation: filter console/OTLP output by the `RunId` log scope.

For stage-level diagnostics, set `Logging__LogLevel__ReviewForge.Core.Pipeline.Stages=Debug`
for review stages and `Logging__LogLevel__ReviewForge.Core.Resolve.Stages=Debug` for
resolve stages, then filter logs by `RunId` and `Stage`. Stage debug events
record decisions, bounded counts, IDs, and verification/publish checkpoints rather than
prompts, comment bodies, source text, clone URLs, or credentials. Keep the category at
`Information` by default to avoid high-volume per-finding and per-thread logs; restrict
access and retention even for debug logs because file paths and PR metadata can be
sensitive.

Backends:

- **Dev** — the Aspire dashboard (see "Dev loop").
- **Prod (optional)** — the compose `observability` profile runs a standalone Aspire
  dashboard. For another backend, set `OTEL_EXPORTER_OTLP_ENDPOINT` (+ `_HEADERS`) to an
  OTLP collector supported by the platform.
- **Repository-owned dashboards and searches** — none. Operators must use the configured OTLP
  backend's native queries and dashboards. The structured run fields above remain the
  correlation contract.

Rollout gates: green `dotnet test` and inert instruments (no exporter) → 24h staging
log-volume check → traces/metrics/logs arrive in the configured backend → a synthetic failure
can be located by `RunId` and `Stage`.

## Tests and coverage gate

```bash
dotnet test
dotnet test tests/ReviewForge.Core.Tests /p:CollectCoverage=true
```

Every production-code test project enforces **at least 95% line coverage** via coverlet
(`Threshold=95`) on its own SUT assembly across all supported operating systems.
Vendor-only adapters such as `AdoPullRequestSource`, `LibGit2SharpGitOps`, and `Program.cs` are
excluded by design; all application logic remains covered. `ReviewForge.Architecture.Tests` is
the deliberate exception: it validates assembly boundaries (NetArchTest) and covers no
production code, so it carries no coverlet threshold.

## Extension points

- **New PR host** (GitHub, GitLab): implement `IPullRequestSource` — pipeline untouched.
- **New reasoning provider**: implement `IChatClientFactory` (see `ChatClientFactory`).
- **Enrichment (CRG/MCP)**: implement `IContextEnricher`, register in DI — fail-safe contract.
- **Organization code search**: implement `IOrgCodeSearch` for Zoekt or Azure DevOps Code
  Search; candidate evidence is still reread from the run's pinned mirror commit.
- **Prompt tuning**: `Review:PromptOverridePath` points at a markdown file; the embedded
  default lives in `src/ReviewForge.Core/Templates/Prompts/review-system.scriban`.
  Overrides remain literal Markdown, not executable templates. See
  [text templates](src/ReviewForge.Core/Templates/README.md) for embedded prompt and comment editing.
- **Finding identity**: `DedupeKey` = ruleId + file + normalized snippet (no line numbers —
  shift-proof across force-pushes). Bot threads carry the key in ADO thread Properties.

## Security constraints

- Agent filesystem is read-only, rooted at the checkout, escape-proof, deny-regex for
  `.git`, `.env*`, `*.pem`, `*.key`, `secrets`. No shell tool exists.
- ADO writes happen only in stages 8–10. PAT is never logged.
- Codex auth file is rewritten atomically (temp + move) on token rotation.
- No engine fallback: a failed stage fails the run (exit/visible in status), never silently.

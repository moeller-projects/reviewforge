# Operations

For operators deploying ReviewForge and maintainers validating changes. Setup and rollout
sections are how-to; endpoint/options tables are reference. Publication/recovery contracts
and their test citations live in [architecture](architecture.md). This guide records intended
operation, not a live-service, provider, browser or deployment verification result.

## HTTPS and local development

Service, CLI, dashboard and MCP share **https://localhost:9090**. Trust a development
certificate (`dotnet dev-certs https --trust`) before `dotnet run --project src/ReviewForge.Service`.
Do not run standalone Service and Aspire on that port together. Use a dedicated production
identity rather than a developer's personal Codex account.

Supply secrets only through the supported environment/auth boundary:
`REVIEWFORGE_ADO_PAT`, `REVIEWFORGE_API_KEYS` (comma/semicolon-separated for rotation),
`OPENAI_API_KEY`, or Codex OAuth `~/.codex/auth.json`. Keep the Codex directory owner-only
(`chmod 700 ~/.codex`, `chmod 600 ~/.codex/auth.json`); the service tightens file permissions
on load/persist, but operators own directory permissions. Rotation uses temp-file + atomic
move: mount the **directory read-write**, not an individual read-only file. Never log,
commit or serialize secret values.

For Aspire use `aspire run` from the repository root or
`dotnet run --project src/ReviewForge.AppHost`. Configure its secret parameters `ado-pat`,
`openai-api-key`, `api-key` using the AppHost's user-secrets facility. Aspire injects
`OTEL_EXPORTER_OTLP_*` and uses `Path.GetTempPath()/reviewforge` for workspace storage;
no OTLP endpoint is hardcoded. Its telemetry dashboard is not the PR review dashboard.

After building the CLI, submit/status examples (replace placeholders; don't store keys in scripts):

```text
dotnet src/ReviewForge.Cli/bin/Debug/net11.0/reviewforge.dll submit --org my-org --project my-project --repo my-repo --pr 1234 --api-key <key>
dotnet src/ReviewForge.Cli/bin/Debug/net11.0/reviewforge.dll status --run-id <guid> --api-key <key>
```

### Docker deployment

Follow [certificate setup, client trust and deployment limits](dashboard.md#https-and-deployment)
before `docker compose up --build`. Configure `ADO_ORG_URL`, `ADO_PROJECT`, credentials,
`REVIEWFORGE_TLS_CERT_PATH` (PFX private key/chain), `REVIEWFORGE_TLS_CA_PATH` (public CA PEM)
and `REVIEWFORGE_TLS_CERT_PASSWORD`. Compose mounts TLS files read-only at
`/https/reviewforge.pfx` and `/https/ca.pem`; uid **1654** must be able to read them.
Container and host HTTPS use port 9090; the healthcheck validates both CA trust and localhost
hostname. Never use `-k` or disable certificate validation.

The multi-stage Alpine image runs as non-root `app` (uid 1654). LibGit2Sharp/SQLite use
bundled native binaries; a git executable is not required. Compose uses a read-only rootfs,
`tmpfs /tmp`, `cap_drop: ALL`, `no-new-privileges`, loopback binding (`REVIEWFORGE_BIND`
overrides), and a locally built `reviewforge:latest` without registry pull. CI publishes
`sha-<commit>` tags. Runtime TLS, `.env*` and local `config.*.toml` overrides are excluded
from the build context.

| Writable mount | Purpose and handling |
| --- | --- |
| `reviewforge-data` → `/var/reviewforge` | SQLite `reviewforge.db`; `Workspace__WorkDir=/var/reviewforge/work`; head checkouts `work/checkouts/<repository>/<head>`, mirrors `work/mirror/<repository>`, artifacts `work/findings/{runId}.jsonl` |
| `${CODEX_AUTH_DIR:-~/.codex}` → `/home/app/.codex` | Directory read-write for atomic refresh; `chown -R 1654:1654 ~/.codex`, directory mode 700, auth file 600 |
| `/tmp` | Temporary runtime writes; not durable storage |

Use `docker logs -f reviewforge` and `docker compose exec reviewforge ls /var/reviewforge/work/checkouts`
for basic inspection. Eviction removes idle checkouts, not mirrors.

Contracts: [ArchitectureTests.cs](../tests/ReviewForge.Architecture.Tests/ArchitectureTests.cs),
`Cli_and_aspire_share_the_services_https_origin`,
`Container_exposes_only_https_and_checks_health_with_certificate_validation`.
These inspect configuration; they do not prove a deployed container works.

## API, MCP and dashboard

API clients use `X-Api-Key`. Dashboard sessions are accepted only on designated routes;
every session-authenticated POST requires antiforgery validation. Discovery, resolution
submission and MCP remain API-key-only. Sessions have a fixed eight-hour maximum, are
invalidated at restart and currently support a single service instance. See the
[dashboard API and antiforgery reference](dashboard.md#api-and-antiforgery-reference)
for the complete history/details/decision/capability/publication/reconciliation routes.
No transcript or model-call profiling endpoint is provided.

| Route | Behavior |
| --- | --- |
| `POST /reviews` | Normal enqueue; 202 `{runId,statusUrl}`; 400 invalid, 401 unauthorized, 409 same PR in flight (conflicting run ID), 429 rate limit, 503 queue full |
| `GET /reviews/{runId}` | Bounded tracker, then durable queue/store read-through; queued/finalized runs remain visible after restart |
| `POST /resolutions` | Opt-in resolution; shared PR claim |
| `POST /reviews/discover` | Organization sweep; 200 DiscoveryReport with candidates/interesting/enqueued/skipped and reasons |
| `GET /health`, `GET /alive` | Unauthenticated store-backed readiness and process liveness respectively |
| `POST /mcp` | Streamable HTTP MCP; status rate-limit policy (JSON-RPC uses POST) |

Submission defaults to 10 permits/60 seconds (`Api:SubmitPermitLimit`, `SubmitWindowSeconds`).
Rate limiting precedes endpoint-filter auth: rejected requests still consume permits. It
partitions by remote IP, never untrusted presented keys. The host does not configure trusted
forwarded headers; behind a proxy clients can share one partition. Consult the deployment
limits before exposing it remotely.

MCP tools share `RunSubmissionService` with REST: `enqueue_review`, `enqueue_review_draft`,
`get_review_findings`, `publish_review_findings`, `enqueue_resolution`, `get_review_status`,
`list_open_prs`. Submission returns `{accepted,runId,statusUrl,error}` without internal
conflict/full-queue retries. Draft requires enabled verification; resolution requires enabled
Resolve. Findings return stable IDs and verification/explanation (legacy metadata may be null).
Publish-all omits ineligible/unapproved findings; publication itself cannot approve Unverified.
`list_open_prs(project?,repositoryId?,maxResults=100)` is bounded: narrow filters on `truncated`.
Connect to `https://localhost:9090/mcp` with `X-Api-Key`; `api_key` query auth is an alternative
**only on `/mcp`**. Prefer the header: query strings can appear in request logs.

Open `/` to sign in, `/dashboard/start` for Draft (default) or confirmed Normal submission,
and `/dashboard/runs/{runId}` for decisions and publication. Neither ordinary enqueue sets
`forceReview`. Only explicit confirmed same-head rerun uses `forceReview=true`; it bypasses
same-head suppression only, not draft-PR, claim, authorization or publication safeguards.
Draft can inspect draft PRs/already-reviewed heads without changing automatic gates.
Unknown outcomes require reconciliation, not blind retry. Later plain publication does not
refresh the dated source summary/vote or start fixes. Use the [dashboard guide](dashboard.md)
for filters, frozen bulk decisions, price-estimate limitations, keyboard shortcuts and release gaps.

`ApiDocs:Enabled=false` by default. Opt-in exposes `/openapi/v1.json` and `/scalar/v1`;
`Title`/`Version` customize metadata. Startup warns if keys are absent, but that warning is
not authorization of the documentation routes.

Contracts: [ApiKeyAuthTests.cs](../tests/ReviewForge.Service.Tests/ApiKeyAuthTests.cs),
`Reviews_endpoints_return_401_without_api_key`,
`Rate_limit_is_not_reset_by_unauthenticated_key_values`,
`Mcp_middleware_passes_valid_query_key_to_next`, `Filter_does_not_accept_query_key_on_reviews`;
[DashboardSessionSecurityTests.cs](../tests/ReviewForge.Service.Tests/DashboardSessionSecurityTests.cs),
`Sessions_have_no_key_claims_are_bounded_and_revocable_with_fixed_expiry`;
[ReviewForgeMcpToolsTests.cs](../tests/ReviewForge.Service.Tests/ReviewForgeMcpToolsTests.cs),
`Mcp_publication_never_approves_or_starts_fixes_and_uses_plain_shared_writer`.

## Configuration and compatibility

The checked-in [config.toml](../src/ReviewForge.Service/config.toml) and typed option classes
are the complete configuration reference. Precedence, later wins: base TOML →
`config.{Environment}.toml` → environment → command line. Typed validation fails at startup.
Reloadable TOML providers do **not** make long-lived `IOptions` consumers automatically live-reload;
plan a restart for changes unless a consumer explicitly supports reload.

Environment names use `__`, e.g. `Review__MaxIterations`. The old `ReviewForge:*` /
`ReviewForge__*` layout is incompatible; use `Ado`, `Api`, `ApiDocs`, `AutoFix`, `Discovery`,
`Git`, `Host`, `Persistence`, `Reasoning`, `Resolve`, `Review` (including `Enrichment`),
`VerifyFindings`, `Workspace`. Old standalone Enrichment/RepoReadTools/Sharding keys are not
aliases. [Configuration audit](configuration-audit.md) retains all cleanup candidates,
including validation, callers and evidence required before any future removal.

| Setting | Default / operational meaning |
| --- | --- |
| `Review:ReasoningEffort` | Unset: provider default; None/Low/Medium/High/ExtraHigh. Deployed Codex model may restrict/ignore it |
| `Reasoning:FollowUpModel` | Unset aliases Fast tier to full `Model`; configured model must share provider prefix or startup fails. Follow-up/commanded passes use Fast |
| `Reasoning:MaxConcurrentRequests` | Unset: `Host:WorkerCount × 2`; process-wide HTTP governor across tiers. `GovernorAcquireTimeoutSeconds` timeout fails visibly, not engine fallback |
| `Host:WorkerCount` | Unset: processorCount/2 clamped 2–8, validated 1–64 |
| `Review:TrivialDiffSkipEnabled` | True: no model when eligible post-exclusion additions are empty and no pending discussion work; deterministic analyzer still runs. False restores model path |
| `Review:CleanRunVote` | NoResponse; Approved/ApprovedWithSuggestions/None supported. None leaves prior vote untouched |
| `Review:IncludeSuggestedFix` | True; false omits prose Suggested fix from outgoing plain findings, including later publication, not stored/API suggestions or actual fix blocks/replies |
| `Review:GrepMaxMs` / `GrepMaxLines` | 10000 / 200000 aggregate per-call search budgets for Grep/FindReferences; marker on truncation, not match-count caps or whole-run timeout |
| `Review:Enrichment:SymbolUsageEnabled` | False; optional symbol-usage enrichment |
| `Review:MaxDiffChars` / `MaxDiffCharsPerFile` | 200000 / 40000; truncation marked |
| `Review:MaxDiffBytes` / `MaxDiffBytesPerFile` | 4 MiB / 256 KiB; `DiffExcludeGlobs` replaces default lockfile/generated exclusions when set |
| `Git:MaxConcurrency` | Unset: processorCount/2 clamped 2–4; dedicated LibGit2Sharp scheduler |
| `Git:TargetedFetchEnabled` | CLR absent-config false, shipped TOML true. True ensures pinned SHAs, with verified all-head fallback; new mirrors still clone. False uses all-head fetching |
| `Host:StaleShellMinutes` | 10, positive; **one-shot startup** failure finalization of older incomplete shells, preserving findings. Not a periodic timer or queue lease timeout |
| `Persistence:Retention:Days` / `MinRunsPerPr` | 30 / 5; discovery tail pruning at most hourly; keep latest completed and minimum history, plus protected pending obligations |
| `Host:OtlpEnabled` | Opt-in export without an endpoint variable; standard OTLP endpoint variables also enable export, including per-signal variants |

### SQLite and migration safety

Migrations are awaited before workers/HTTP traffic start. The next deployment requires a
fresh database; legacy adoption is unsupported. Runtime and EF tooling share configuration/path
resolution. Follow [database migrations](database-migrations.md) for tooling, backup and locks.

The queue is always durable SQLite on the store database, not an optional memory backend.
`Persistence:JournalMode=Wal` is shipped; store/queue apply WAL with synchronous NORMAL.
`Delete` uses rollback journal with FULL synchronous. WAL requires suitable filesystem locking;
prefer local disk and evaluate Delete for incompatible/network filesystems. Tests of pragmas
and concurrent readers are not filesystem/power-loss certification. Do not assume only one
review could be lost: queue, output obligations and completion evidence also live in this database.
Durability requirements, filesystem behavior and backup recovery need deployment verification.

Before DOWN migration, drain pending source attempts/envelopes, legacy checkpoints, scoped queue
work and canonical pushed outcomes and take a backup. Never discard pending history to downgrade.

Contracts: [SqliteFindingStoreTests.cs](../tests/ReviewForge.Infrastructure.Tests/SqliteFindingStoreTests.cs),
`Wal_mode_applies_synchronous_normal_to_store_connections`,
`Wal_mode_allows_readers_during_an_open_writer_transaction`,
`Delete_mode_keeps_rollback_journal_with_full_synchronous`;
[ShellReaperServiceTests.cs](../tests/ReviewForge.Service.Tests/ShellReaperServiceTests.cs),
`Reaper_finalizes_stale_shells_preserving_finding_rows_and_backoff_applies`.

Configuration/startup contracts:
[OptionsValidationTests.cs](../tests/ReviewForge.Service.Tests/OptionsValidationTests.cs),
`Valid_config_resolves_all_options`, `Legacy_reviewforge_section_is_not_an_alias`,
`AutoFix_commit_on_head_requires_commit_identity_when_enabled`;
[DurableQueueRestartTests.cs](../tests/ReviewForge.Service.Tests/DurableQueueRestartTests.cs),
`Startup_applies_migrations_before_serving_even_without_workers`,
`Startup_rejects_unversioned_owned_tables_instead_of_resetting_them`,
`Queued_run_survives_restart_and_status_reads_through_queue_and_store`;
[CodexCredentialTests.cs](../tests/ReviewForge.Infrastructure.Tests/CodexCredentialTests.cs),
`Expiring_token_is_refreshed_and_persisted_atomically`, `Refresh_persists_with_owner_only_permissions`.

## Opt-in fixes, verification and resolution

AutoFix is off by default; Suggestion is the default output. Keep comment-only credentials
for suggestions. CommitOnHead also needs ADO **Contribute** on target repositories; branch
policy rejection is a visible configuration failure, not a transient retry opportunity.
No force push, rebase or new PR is ever used. See [fix contracts](architecture.md#authorized-fixes-and-ordinary-resolve)
for origin/approval, private checkouts, exact `/fixit`, source-tip CAS and recovery constraints.

| AutoFix option | Default / constraint |
| --- | --- |
| `Enabled`, `AllowedAuthors` | False / empty; immutable creator IDs only, empty disables eligibility |
| `AllowedRuleIds`, `AllowAllRules` | Empty / false; intersect with registry; AllowAllRules selects registered fixers only. Unregistered listed rules warn |
| `PublishMode` | Suggestion or CommitOnHead; StackedBranch reserved, unsupported |
| `CommitGranularity` | PerFix (same-file fixes coalesce); Single supported |
| `CommitAuthorName`, `CommitAuthorEmail` | Null; required for enabled commit mode; email also participates in loop suppression |
| `MaxFixesPerRun` | 3, shared accepted budget, deterministic-first |
| `EnableThreadFixCommands`, `FixPassMaxIterations` | False / 8 |

AutoFix works with Resolve disabled and never runs Resolve verification. Exact creator
`/fixit` on an eligible anchored active thread uses a newer-than-watermark command; optional
manual `fixThreadId` narrows to that exact command, not the first arbitrary eligible thread.
Bot-loop discovery suppression requires both exact `ReviewForge-Run:` trailer and configured
author email; manual review can still inspect bot heads. Legacy pushed-fix recovery remains active.

`VerifyFindings:Enabled=false` by default. Normal requests still complete with disabled
verification; model candidates are Unverified/Human-only. Draft requires enabled verification.
Shipped TOML defaults: `MaxFindings=20`, `ContextLines=15`, `MaxIterations=25`, `MaxToolCalls=12`,
`MaxTokens=1000000`, `TimeoutSeconds=60`, `MaxPromptChars=24000`. Highest severity is considered
first; excess ordinary candidates remain Unverified. See [verification contracts](architecture.md#sandbox-prompts-and-verification)
for strict draft errors, abstention, suggestion handling and shared session budgets.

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

Ordinary Resolve is independently off by default. Enabled Resolve requires immutable
`AllowedAuthors` creator IDs and `AutoFix:CommitAuthorName` / `AutoFix:CommitAuthorEmail`
at startup, independently of whether AutoFix itself is enabled. Discovery/command runs enforce allowlist/watermark;
authenticated manual `POST /resolutions` bypasses those two gates, but not draft rejection,
command filtering or the shared PR claim. `RequireCommand=true` collects only active threads
whose latest human comment is a creator `/resolve`; plain comments neither trigger nor enter
that run. With false, other eligible human comments can be triaged/answered.

| Resolve option | Default / meaning |
| --- | --- |
| `Enabled`, `AllowedAuthors`, `AllowedCommenters` | False / empty / empty; empty commenters means PR creator only |
| `MaxThreadsPerRun`, `MaxWritableFiles` | 10 / 8; set writable files to 0 for triage-only rollout |
| `FixPassMaxIterations`, `TriageBatchSize` | 8 / 20; independent triage batches, not edit concurrency |
| `CommitGranularity`, `SetFixedStatus` | PerThread / false; human threads remain open |
| `VerifyCommand`, `VerifyTimeoutSeconds` | Null / 600; optional argv, never shell interpolation |
| `DiscoveryEnabled`, `RequireCommand` | False / false; deferred retries still require discovery enabled, and clear collection watermark |

**Operator verification is not sandboxed.** `Resolve:VerifyCommand` executes PR-controlled
checkout content with the service account's host permissions and inherited environment.
Isolate that identity and do not expose secrets to verification. The agent's no-shell guarantee
does not restrict this operator-configured host process. Recovery can reconcile canonical push
ancestry and exact bot replies without invoking a model/editor/commit/push; ambiguous outcomes
remain pending and block new work, not an invitation to repost.

Contracts: [ResolveStageBoundaryTests.cs](../tests/ReviewForge.Core.Tests/ResolveStageBoundaryTests.cs),
`Triage_batches_and_fix_passes_run_as_independent_agent_calls`,
`Fix_pass_cannot_edit_a_file_outside_its_planned_writable_set`,
`Ordinary_resolve_recovers_canonical_push_before_specific_reply_and_never_uses_legacy_reply`.

## Discovery, retries and checkout storage

`POST /reviews/discover` inspects active PRs across organization projects/repositories.
`TargetBranches` defaults to main/develop (case-insensitive short names); `Creators` matches
ID or name. A configured `SweepInterval` requires nonempty Creators unless
`AllowAllCreators=true` explicitly permits everyone, including external contributors.
CLR unset interval disables background sweep, but shipped TOML enables **15 minutes** with
`AllowAllCreators=false` and a placeholder creator ID. No Production override is shipped:
configure the allowlist before deployment.

`MaxEnqueuesPerSweep=20`, `MaxDegreeOfParallelism=4` (1–16). Metadata gates reject draft,
branch and creator mismatches before expensive context work; linked work items and same-head
human-comment history further filter ordinary reviews. In-flight claim attribution precedes
ordinary failure backoff. Exact command/recovery paths have their own precedence; `/fixit`
scope is not swallowed by Resolve. Queue-full/enqueue-cap are scheduling outcomes, not successful
reviews. The per-run gate is the final dedupe authority.

`FailureBackoffBase=00:30:00`, `FailureBackoffMax=08:00:00`: ordinary repeated failures double
to the cap; success/different reviewed head resets, headless fetch failures count, incomplete
shells do not count until finalized. Exact resolve/fix commands bypass ordinary failure backoff.
`WarmupEnabled=false`, `WarmupMaxPerSweep=5`, `WarmupConcurrency=2`: best-effort mirror prefetch
with logged/counted failures. Warmup is an optimization; acquire still ensures required commits.
Successful pooled acquisition timing includes boolean `reused=true` on the existing-head
fast path and `reused=false` on materialization. Failed acquisitions retain timing without
that tag. Filter to tagged acquisitions when measuring reuse; the pool and settings remain.
These measurements alone do not prove a performance improvement or justify pool removal.

Workers share a **fixed-capacity 100** ingest queue. Claimed durable rows have a ten-minute
lease renewed every three minutes; rejected/throwing renewal fences publication and cancels
execution. In-process PR claims have no TTL and release in cleanup; restart reacquires at
dequeue. Recovery uses frozen source/fix obligations before marker shortcuts rather than
blindly rerunning models. `RunTracker` is a bounded transient cache (24 hours, 10k entries,
sticky terminal state); durable read-through supplies queued/finalized status.

Pooled per-head checkouts remain read-only under leases. `Workspace:Checkout` controls
`Enabled`, `MaxAge`, `MaxCheckoutsPerRepo`, `SweepInterval`, `MaxTotalBytes` (20 GiB; zero disables the global budget) and
`PrivateMaxAgeMinutes` (60). Idle age/capacity/size eviction never deletes mirrors or held
leases. Private checkout crash cleanup runs at startup and later by age, protected by OS-backed
files in `Workspace:WorkDir/locks` across local processes. Cleanup clears read-only attributes
and retries brief Windows sharing violations; failures wait for a later sweep.

Contracts: [DiscoveryServiceTests.cs](../tests/ReviewForge.Service.Tests/DiscoveryServiceTests.cs),
`In_flight_claim_wins_over_backoff_attribution`,
`Fixit_discovery_preserves_exact_scope_and_is_not_swallowed_by_resolve`,
`Warmup_failure_does_not_fail_the_sweep`, `Warmup_is_disabled_by_default_and_issues_zero_git_calls`;
[RepoCheckoutPoolTests.cs](../tests/ReviewForge.Core.Tests/RepoCheckoutPoolTests.cs),
`Acquire_ensures_commits_before_checkout`, `Evict_skips_a_checkout_held_by_a_lease`,
`AcquirePrivate_uses_run_scoped_path_and_disposal_deletes_it`,
`Startup_recovery_in_another_pool_cannot_delete_a_live_private_checkout`,
`Acquire_telemetry_distinguishes_materialization_from_reuse`.

## Observability and development verification

`ActivitySource`/`Meter` are `ReviewForge`: `review.run` with nested `stage.*`, discovery
trace links, lifecycle/stage/queue/claim/LLM/finding/ADO/enrichment/checkout metrics. Structured
log scopes include `RunId`, `PrId`, `Org`, `Project`, `RepositoryId`, `HeadSha`, `Stage`.
Filter console/OTLP by RunId and Stage. Useful signals include `reviewforge.queue.depth`,
`reviewforge.queue.rejected_total`, `reviewforge.queue.reclaimed_total`,
`reviewforge.llm.governor.wait_ms`, `reviewforge.llm.governor.timeout_total`,
`reviewforge.discovery.warmup.total` and warmed acquire timing. Verifier rejection counts
(`reviewforge.findings.verifier_rejected_total`) are model decisions, not false-positive rates.

Use `Logging__LogLevel__ReviewForge.Core.Pipeline.Stages=Debug` or
`Logging__LogLevel__ReviewForge.Core.Resolve.Stages=Debug` temporarily. Debug events expose
bounded decisions/IDs/checkpoints rather than prompts, bodies, source text, clone URLs or
credentials. Keep Information by default; restrict log access/retention because paths and PR
metadata can still be sensitive. No transcripts/detailed call profiling are restored; optional
diagnostics must never gate the independent completion marker or queue acknowledgement.

Compose has no telemetry export by default. Optional standalone dashboard:

```bash
OTEL_EXPORTER_OTLP_ENDPOINT=http://dashboard:18889 docker compose --profile observability up -d
```

Its UI is localhost-bound at `http://localhost:18888` and otherwise unauthenticated; front it
with authenticated access for remote use. It ingests scoped log properties too. Alternatively
configure `OTEL_EXPORTER_OTLP_ENDPOINT`/`OTEL_EXPORTER_OTLP_HEADERS` (or per-signal variants)
for a collector; never hardcode credentials/endpoints. There are no repository-owned backend
dashboards/searches. Operator rollout checks: green tests with inert instruments, staging
log-volume observation (24 hours), backend arrival of traces/metrics/logs, then locate a
synthetic failure by RunId/Stage. These are required checks, not verified claims here.

Telemetry contract: [TelemetryTests.cs](../tests/ReviewForge.Core.Tests/TelemetryTests.cs),
`RegisterGauges_reports_live_delegate_values`, `Stage_duration_uses_only_bounded_tags`,
`Requested_cancellation_is_not_recorded_as_failure`. Backend arrival and staging volume remain
operator checks, not properties established by these tests.

Development commands:

```bash
dotnet build
dotnet test
dotnet test tests/ReviewForge.Core.Tests /p:CollectCoverage=true
```

Every production-code test project enforces **≥95% line coverage on its own SUT on every OS**.
Vendor-only wrappers such as AdoPullRequestSource, LibGit2SharpGitOps and Program are excluded
by design, not application logic. `ReviewForge.Architecture.Tests` is the explicit exception:
assembly-boundary tests cover no production SUT and carry no coverlet threshold. See the
[Core](../tests/ReviewForge.Core.Tests/ReviewForge.Core.Tests.csproj),
[Infrastructure](../tests/ReviewForge.Infrastructure.Tests/ReviewForge.Infrastructure.Tests.csproj)
and [Service](../tests/ReviewForge.Service.Tests/ReviewForge.Service.Tests.csproj) project gates.

Local fake/scripted Windows tests are not Linux/macOS, real-provider, ADO, browser, container,
TLS deployment, filesystem crash recovery, power-loss durability or live-model-quality
verification. The current [lifecycle and contract tests](architecture.md#review-lifecycle-and-durable-authority)
describe source and fix recovery, not proof of those deployment properties.

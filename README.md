# ReviewForge

ReviewForge reviews Azure DevOps pull requests with an agent, checks linked work-item
acceptance criteria, and publishes findings and a reviewer vote. It runs as a .NET 11
ASP.NET service with a review dashboard, REST API, CLI, and MCP tools.

Normal reviews can post automatically but never edit code. Draft reviews let a human inspect
and approve findings before publication. The separate, opt-in Resolve pipeline can edit,
commit, and push changes in response to PR comments.

## Start here

| You want to… | Read |
|---|---|
| Try the service locally | [Run it](#run-it) |
| Review and approve findings | [Dashboard workflow](docs/dashboard.md#start-inspect-and-decide) |
| Connect a script, CLI, or agent-chat client | [API, CLI, and MCP](docs/api.md) |
| Deploy or monitor it | [Operations](docs/operations.md) and [configuration](docs/configuration.md) |
| Change the implementation | [Development](docs/development.md) and [AGENTS.md](AGENTS.md) |

The [documentation index](docs/README.md) separates current guides from historical audits and plans.
Run one Service instance per database. Read the [fresh-database deployment requirement](docs/database-migrations.md#fresh-database-deployment)
before upgrading an existing deployment.

## Architecture

Core owns the domain, pipelines, agent loop, and ports. Infrastructure implements ADO, Git,
chat, filesystem, and SQLite adapters. Service hosts API/MCP, workers, and the Blazor dashboard;
AppHost supplies Aspire orchestration, and CLI is a thin HTTP client.
See the [repository map and extension seams](docs/development.md).

## The review pipeline

Normal reviews run 13 stages plus optional finding verification: fetch context, gate,
prepare, classify, enrich, reason, validate, compare, prepare suggestions, persist a shell,
triage, publish, and finalize. A failed stage fails the run. Gate-skipped attempts never mark
a head reviewed. Draft reviews omit automatic publication and require verification.
See the [stage table and run-kind comparison](docs/reviews.md).

### Duplicate discussion comparison

Fresh Active/Pending and Won't Fix/By Design discussions can cover an existing defect;
materially new evidence or impact remains reportable. Clear duplicates stay visible without
a repeated comment or fix. Publication rechecks comparison; approval does not override it.
See [comparison behavior and limits](docs/reviews.md#duplicate-discussion-comparison).

## Run it

For a container-based toolchain, see [Dev container setup](docs/development.md#dev-container).

For local development, install the SDK selected by [global.json](global.json), currently
.NET 11.0.100. Run the following from the repository root in Bash; use equivalent environment
assignments in PowerShell. Replace placeholders before starting.

1. Configure the actual ADO connection and a model available to your account. The checked-in
   organization/project/model are examples, not deployment settings:

   ```bash
   export Ado__OrgUrl="https://dev.azure.com/my-org"
   export Ado__Project="my-project"
   export Reasoning__Provider="openai-codex"
   export Reasoning__Models__Full__Model="openai-codex:<available-model>"
   ```

2. Supply `REVIEWFORGE_ADO_PAT` and `REVIEWFORGE_API_KEYS` securely through the environment.
   Never put secrets in TOML or commit them. For Codex, provision `~/.codex/auth.json`; its
   directory must permit atomic refresh writes and should be owner-only. For OpenAI instead,
   set `Reasoning__Provider=openai`, a matching Full model, and `OPENAI_API_KEY`.

3. Trust the development certificate and start the Service:

   ```bash
   dotnet dev-certs https --trust
   dotnet run --project src/ReviewForge.Service
   ```

4. Open `https://localhost:9090/` and sign in with a configured API key. Choose **Draft review**
   to inspect findings without automatic PR-host writes. Finding verification is optional;
   enable it with `VerifyFindings__Enabled=true` before startup. Normal review can publish
   comments and change votes.

The shipped file schedules discovery every 15 minutes but uses a non-authorizing placeholder
creator ID. Configure that policy deliberately. CLI request arguments do not replace the
server's ADO connection. See [API/CLI/MCP usage](docs/api.md) for client commands,
[configuration precedence](docs/configuration.md#sources-and-overrides) for private overrides,
and [Docker setup](docs/operations.md#deployment-prerequisites) for container-specific variables
and TLS requirements. Never disable certificate verification.

## PR review dashboard

Use **New review** to choose Draft (default) or Normal. Drafts optionally verify findings and
never publish automatically. On a completed draft, inspect evidence, approve/reject/defer,
then separately confirm **Post approved to Azure DevOps**. Approval is not verification;
unknown publication outcomes require reconciliation.

**Summary** shows conclusions and provenance; **Execution** shows stage timings and tokens,
with an approximate token-cost calculator. Conversations are not stored in the dashboard;
[local agent traces](docs/operations.md#local-agent-traces) are separately opt-in.
Sessions expire after at most eight hours and are invalidated on restart.
See [dashboard workflows, authentication, and release limits](docs/dashboard.md).

## Autonomous comment resolution

Resolve is disabled by default and requires immutable creator authorization plus a commit
identity. It triages comments read-only, edits only a bounded authorized writable set in a
private checkout, and guards pushes with the PR claim and pinned head. Human-authored threads
remain open; `SetFixedStatus` applies only to eligible bot-owned finding threads.

Immutable intents are persisted before pushes. Discovery can confirm remote ancestry and
reconcile captured replies without rerunning edits or pushes; unresolved outcomes stay
fail-closed. Host-run verification commands are not sandboxed. Read the
[rollout and uncertain-push runbook](docs/resolution.md) before enabling writes.

## Dev loop: Aspire vs Docker Compose

Use [Aspire for local development](docs/development.md#aspire) and
[Docker Compose for deployment](docs/operations.md#deployment-prerequisites). Both serve
ReviewForge at `https://localhost:9090`; do not run them on that port simultaneously.
The optional Aspire telemetry dashboard is separate from the PR review dashboard.

## API docs (opt-in)

`ApiDocs:Enabled=true` exposes `/openapi/v1.json` and `/scalar/v1`; schema publication is
off by default. Runtime API keys come only from `REVIEWFORGE_API_KEYS`.
See [API, CLI, and MCP contracts](docs/api.md).

## Configuration

`src/ReviewForge.Service/config.toml` contains required settings and intentional overrides.
Private `config.{Environment}.toml`, environment variables, then CLI arguments override it.
Environment keys use `__`, for example `Review__MaxToolRounds=40`. Restart after application
option changes; provider reload does not refresh captured singleton options.

Model settings use `Reasoning:Models:Full` and `Reasoning:Models:Fast`, with independent model
and effort inheritance. Flat model/effort keys and the old `ReviewForge__*` prefix are unsupported.
Use the [configuration reference](docs/configuration.md) for defaults and retired-key migration,
[operations](docs/operations.md) for storage/restart semantics, and
[SQLite migrations](docs/database-migrations.md) before deploying against any database.

## Auto-fix (off by default)

`AutoFix` prepares deterministic ADO suggestion blocks for allowlisted authors and enabled
registered fixers. The PR author applies them; review runs never edit or push. `/fixit` is
retired and inert. See [suggestion eligibility](docs/reviews.md#deterministic-suggestions).

## Findings verification (challenge stage, off by default)

`VerifyFindings:Enabled=true` adds an independent read-only Fast-tier verifier after
validation. It can confirm, reject, or abstain. Ordinary reviews fail open on verifier errors;
strict drafts fail on unavailable preflight evidence or execution errors, but explicit model
abstentions can complete with findings visibly unverified. Human approval can authorize an
unverified draft finding for that head without changing its verification status.
See [verification outcomes and limits](docs/reviews.md#finding-verification).

### Finding likelihood

Likelihood is informational and independent of severity. It does not change publication,
votes, triage, fix eligibility, or decision defaults. See the
[grade definitions and evidence rules](docs/reviews.md#likelihood).

## Rulebook

Reviews use embedded general, performance, security, always-active lean, and language packs.
Findings require an active retrieved rule and code-backed evidence; pattern matches alone
are insufficient. Overrides and prompts do not establish measured model quality.
See [rulebook policy](docs/reviews.md#rulebook-and-evidence-policy) and the
[evaluation guide](docs/review-policy-evaluation.md).

## Org-wide discovery

Discovery filters organization-wide PRs and enqueues eligible work. Its recovery pass can
also reconcile pending Resolve announcements independently of new-work eligibility.
See [discovery policy, scheduling, and recovery](docs/operations.md#configure-discovery).

## Runtime concurrency and checkout storage

The durable queue holds 100 requests. Worker, provider, and Git concurrency have separate
controls. Active checkout leases prevent eviction; mirrors are retained. Queue recovery
restarts unfinalized requests rather than resuming stages.
See [capacity and restart recovery](docs/operations.md#queue-capacity-and-restart-recovery).

## Observability model

Correlate traces, metrics, and structured logs by run and stage. The review dashboard
retains stage diagnostics, not agent conversations. Optional local agent-history files stay
separate from dashboard/telemetry. OTLP export is opt-in; Compose needs
explicit forwarding for collector authentication headers.
See [monitoring and exporter setup](docs/operations.md#monitor-a-run).

## Tests and coverage gate

```bash
dotnet test
dotnet test tests/ReviewForge.Core.Tests -p:CollectCoverage=true
```

Production-code test projects require at least 95% line coverage on their own SUT assembly;
architecture tests are exempt. See [test conventions and coverage discipline](docs/development.md#tests-and-coverage).

## Extension points

Use existing ports for hosts, providers, and enrichment; keep pipeline behavior independent
of adapters. See [contributor extension seams](docs/development.md#extend-an-existing-seam)
and [embedded text templates](src/ReviewForge.Core/Templates/README.md).

## Security constraints

- Agent reads stay within the checkout and deny `.git`, `.env*`, `*.pem`, `*.key`, and
  `secrets`. There is no shell tool. Resolve edits require an authorized writable set.
- PR-host writes occur during review triage/publication, Resolve push/replies, explicit draft
  publication, and Resolve push-intent recovery. Treat discovery as capable of host writes.
- Never commit or log credentials. Codex refresh requires a writable directory for atomic rotation.
- A failed stage fails the run; there is no silent fallback engine or provider. Documented
  verifier fail-open and enrichment behavior are separate, explicit contracts.
- HTTPS, single-instance operation, and publication/push reconciliation are deployment requirements.
  See [operations](docs/operations.md) before exposing the service.

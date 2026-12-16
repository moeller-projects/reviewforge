# AGENTS.md: ReviewForge

Mandatory instructions for coding agents. Read this before editing. For human onboarding,
use [development](docs/development.md); for deployment, use [operations](docs/operations.md).

## Find the relevant contract

| Change area | Read before changing behavior |
|---|---|
| Pipeline stages, verification, comparison, or suggestions | [Review behavior](docs/reviews.md) and `src/ReviewForge.Service/Pipelines/PipelineDefinition.cs` |
| Resolve authorization, edits, pushes, or recovery | [Resolution](docs/resolution.md) and `src/ReviewForge.Core/Resolve/` |
| Options, model routing, or private overrides | [Configuration reference](docs/configuration.md) and the affected options classes |
| SQLite schema or startup | [Migrations](docs/database-migrations.md) |
| API, MCP, or dashboard authentication | [Client contracts](docs/api.md) and [session/antiforgery rules](docs/dashboard.md#api-and-antiforgery-reference) |
| Prompts or PR comments | [Text templates](src/ReviewForge.Core/Templates/README.md) |

Paths in the table are navigation aids, not substitutes for inspecting callers and tests.
Historical plans and execution ledgers describe earlier revisions; do not copy their option
names or treat their test results as evidence for the current change.

## What this is

Automated PR review and autonomous comment resolution as a service (.NET 11, ASP.NET
minimal API). Normal reviews run 13 stages plus optional finding verification. Drafts also use
optional verification and omit automatic PR-host writes. Resolve uses a separate private-checkout
pipeline with read-only triage, bounded edits, optional host verification, guarded commit/push,
and replies. See [review stages](docs/reviews.md#normal-review-pipeline) and
[Resolve boundaries](docs/resolution.md#pipeline-and-edit-boundaries).

## Layout

```
src/
  ReviewForge.Core/            pure domain + pipeline + agent loop. NO IO adapters, NO vendor SDKs.
    Domain/                    models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
    Analysis/                  DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
                               homoglyph analyzer, PathSafety
    Shared/Editing/            LineEditEngine, HashLineEditor
    Reasoning/                 NativeReviewAgent, RepoReadTools, RepoPathGuard, prompt building,
                               RuleBook + embedded rule-pack JSONs
    Templates/                 embedded Scriban prompts and PR comments
    Resolve/                   triage, writable planning, edits, push intents and recovery
    AutoFix/                   FindingFixerRegistry + deterministic fixers, AppliedFixPersistence
    Workspaces/                RepoCheckoutPool (per-head checkout leases, idle eviction)
    Pipeline/                  ReviewPipeline, Stages/ (one class per stage), CommentFormatter
                               CompareFindingsStage (tool-free; fresh discussions never replace processed threads)
    Ports/                     IPullRequestSource, IFindingStore, IGitOps, IChatClientFactory,
                               IContextEnricher, IReviewQueue, IWorkspaceFs
  ReviewForge.Infrastructure/  adapters: Ado/ (ADO SDK + retry), Git/ (LibGit2Sharp + scheduler),
                               Codex/ (OAuth file), Chat/ (OpenAI/Codex clients + LLM governor),
                               Persistence/ (SQLite via EF Core), Filesystem/ (IWorkspaceFs)
  ReviewForge.Service/         host: Endpoints, Queue/ (RunTracker, InFlightClaims,
                               QueueLeaseHeartbeat), Security/ (API keys, dashboard sessions),
                               Dashboard/ + Components/ (Blazor UI),
                               hosted workers (ReviewWorker, DiscoverySweepWorker,
                               CheckoutEvictionWorker, ShellReaperService),
                               Pipelines/ (AgentFactory, ReviewPipelineBuilder, StageCatalog),
                               Program.cs
  ReviewForge.AppHost/         Aspire orchestration (dev dashboard, OTLP injection, secret params)
  ReviewForge.Cli/             thin HTTP client (submit / status); all logic is server-side
tests/
  ReviewForge.Testing/         shared fakes (FakePullRequestSource, FakeFindingStore, FakeGitOps,
                               FakeEnricher, FakeChatClientFactory) + ScriptedChatClient
  ReviewForge.{Core,Infrastructure,Service}.Tests/
  ReviewForge.Architecture.Tests/  assembly-boundary tests; no coverlet gate by design
```

Prompts and PR comment layouts are embedded Scriban resources under src/ReviewForge.Core/Templates/
(Prompts/ and Comments/), rendered through ITextTemplateRenderer. Keep sanitization, budgets and
publication guards in C#, not templates. Only the PR review agent prompt is overridable via
Review:PromptOverridePath (literal Markdown, never evaluated as Scriban); Resolve edit and
triage prompts are intentionally not overridable. Tool schemas and rule packs stay
with their existing implementations.

## Hard rules (do not violate)

1. **Ports and adapters.** `ReviewForge.Core` must stay free of IO adapters and vendor
   SDKs. New PR host → implement `IPullRequestSource`. New reasoning provider → implement
   `IChatClientFactory`. Enrichment → `IContextEnricher` (fail-safe contract). The
   pipeline must not change for a new adapter. Direct-IO exception, deliberate:
   `Analysis/PathSafety.cs` performs symlink resolution (Directory/File.Exists, LinkTarget)
   as the agent sandbox's containment primitive. It is isolated behind PathSafety so it
   can be swapped for a port if Core is ever hosted out-of-process.
   `Shared/Editing/HashLineEditor.cs` (Resolve edit passes)
   is under the same direct-IO exception; see rule 6 for the writable-set discipline. All
   other Core IO goes through `IWorkspaceFs` or is stage-local run-artifact IO documented
   in `<remarks>` (see the `IWorkspaceFs` scope note).
2. **No engine fallback.** A failed stage fails the run visibly. Never add a silent fallback
   engine/provider or hide an exception. Preserve the explicitly documented fail-safe enrichment
   and ordinary-review verifier fail-open contracts; do not generalize them to other failures.
3. **Runtime secrets.** ADO PAT: `REVIEWFORGE_ADO_PAT`. OpenAI key: `OPENAI_API_KEY`.
   Service keys: `REVIEWFORGE_API_KEYS`. Codex OAuth uses `~/.codex/auth.json` with atomic
   refresh writes. Aspire secret parameters become Service environment variables. Never commit,
   log, or include secret values in diagnostic/configuration payloads.
4. **Persistence discipline.** Gate-skipped attempts never create `ReviewRun` history or mark
   a head reviewed. Durable queue rows and transient tracker status do not change that rule.
   Draft and Resolve runs must not establish ordinary-review head coverage.
5. **Coverage gate.** Every production-code test project enforces ≥95% line coverage
   (coverlet `Threshold=95`) on its own SUT assembly across all operating systems.
   The `ReviewForge.Architecture.Tests` project is the explicit exception: it validates
   assembly boundaries and covers no production code, so it deliberately has no coverlet
   threshold. Delete tests together with the code they cover; never keep unused production members
   or add assertion-free tests to hold coverage. If a deletion drops a project below 95%, add
   meaningful tests for remaining uncovered behavior in the same change. Any logic added to a
   production-code test project must be covered or explicitly excluded with justification
   (`[ExcludeFromCodeCoverage]` is reserved for pure vendor-SDK wrappers like
   `AdoPullRequestSource`, `LibGit2SharpGitOps`, `Program.cs`).
6. **Agent sandbox.** `RepoReadTools` (agent reads) is read-only, rooted at the checkout,
   escape-proof, deny-regex for `.git`, `.env*`, `*.pem`, `*.key`, `secrets`. The agent has
   no shell. Review runs use pooled read-only checkouts; deterministic fixes only publish
   suggestions and never edit or push. Resolve runs use `HashLineEditor` in a private
   run-scoped checkout, sharing `RepoPathGuard` containment and deny rules and a writable
   set computed from triaged, commenter-authorized, anchored comments. Resolve triage is
   structurally read-only: no edit or finding-recording tools are registered. The agent
   never invokes external processes.
7. **Codex auth file** is rewritten atomically (temp + move) on token rotation. Any mount
   or path you introduce must preserve that (directory mount, read-write).
8. **Fix and resolve discipline.** Review auto-fixes are deterministic suggestion blocks
   only and require both an allowlisted author and a registered, enabled fixer; a failed gate
   means a plain finding comment. `/fixit` is retired and inert, not an alias. Reviews never
   edit checkouts, create commits, or push. The legacy pushed-review-fix recovery and table are
   removed; do not confuse them with supported Resolve push-intent recovery. `DropPushedFixes`
   is safe only when every deployment target uses a fresh database.
   `/resolve` is the only code-edit path: commit identity
   is configured under `Resolve`, fixes follow triage and bounded writable-set planning, and
   pushes require the PR claim, pinned head, and fast-forward compare-and-swap. Each push has an
   immutable, bounded, run-scoped intent persisted before the external write. Unknown outcomes are
   reconciled from remote ancestry and captured replies only; never retry a push or rerun edits.
   Discovery recovery confirms reachable intents and reconciles captured replies under the PR
   claim; absent remote ancestry leaves them unresolved. Retention preserves both unconfirmed
   and confirmed-but-unreplied intents. AI-drafted resolve changes are labeled. Discovery and
   `/resolve` command runs require the immutable
   creator allowlist and comment watermark. With `Resolve:RequireCommand=true`, new requests
   require an active thread whose latest human comment is a creator-authored `/resolve` command.
   Previously deferred active threads may be recollected without a new command. Automatic deferred
   retries require `Resolve:DiscoveryEnabled=true`; manual submissions do not enable or require
   discovery. An
   authenticated manual `POST /resolutions` bypasses the allowlist and watermark but still
   respects command filtering, rejects drafts, and shares the PR claim. Resolve outcomes are
   persisted before replies so recovery can reconcile them. Human-authored threads always remain
   open; `SetFixedStatus` may mark only eligible bot-owned finding threads Fixed. Never resolve
   another person's thread. Never leave a pooled checkout dirty.
9. **Local agent traces are explicitly opt-in.** `AgentTrace` may export bounded, sanitized
   session-history snapshots to private local JSON/Markdown files only, disabled by default.
   Never export raw sessions, opaque/protected reasoning data, credentials, or raw SDK state;
   add no transcript database, endpoints, or automatic publication. Files remain sensitive.
   Trace failures produce content-free warnings and must not change agent outcomes, cancellation,
   verification policy, or Resolve recovery. This is a diagnostic exception, not an engine fallback.
   Preserve the independent durable completion rule: `IRunExecutionStore` completion markers must
   remain independent of any diagnostic payload, expiry or execution content, and execution
   finalization must not depend on diagnostic persistence. Trace files never authorize replay.
   See `docs/model-profiling.md` for historical metadata profiles.

## Conventions

- `Directory.Build.props`: `net11.0`, nullable enable, implicit usings, `LangVersion=latest`.
  Experimental APIs suppressed centrally (`MAAI001`, `OPENAI001`, `MEAI001`).
- Options are typed records/classes with DataAnnotations, validated fail-fast at startup.
  Config sections: `Ado`, `AgentTrace`, `Api`, `ApiDocs`, `AutoFix`, `Discovery`, `Git`, `Host`, `ModelProfiling`,
  `Persistence`, `Reasoning`, `Resolve`, `Review` (incl. `Review:Enrichment`), `VerifyFindings`, `Workspace`.
  Environment overrides use double underscore, e.g. `Review__MaxToolRounds=50`.
  Keep TOML examples minimal; supported advanced overrides and defaults are documented in
  `docs/configuration.md`. Model specs use `Reasoning:Models:Full` / `Fast` with independent
  `Model` and `ReasoningEffort`; Fast inherits omitted values from Full. Do not retain
  flat model aliases, legacy effort settings, or request-effort fallback plumbing.
- Tests: xUnit, no mocking framework; hand-written fakes live in `ReviewForge.Testing`.
  Service tests run the real host in-process via `WebApplicationFactory<Program>` with
  fakes swapped in DI. `ScriptedChatClient` scripts the agent loop's tool calls.
  New doubles go to `ReviewForge.Testing` unless provably single-use; dependency-direction
  changes require an architecture-test change in the same PR.
  `ReviewForge.Testing` is the canonical shared-double layer; configure its narrow
  `ThrowOn*` knobs for failure paths instead of adding duplicate throwing subclasses.
- Commits: Conventional Commits (`feat`, `fix`, `refactor`, `test`, etc.), imperative,
  no trailing period.
- Docs: route readers through `docs/README.md`. Keep defaults and retired keys in
  `docs/configuration.md`, contributor workflows in `docs/development.md`, and operational
  procedures in the appropriate operator guide. Update the affected contract with behavior
  changes; do not duplicate option tables in README or treat historical verification as current.
  Do not document generated test counts.

## Commands

```bash
dotnet build                                        # build everything
dotnet test                                         # full suite incl. coverage gates
dotnet test tests/ReviewForge.Core.Tests -p:CollectCoverage=true
dotnet run --project src/ReviewForge.Service        # serves https://localhost:9090 (requires a certificate)
```

## API and worker boundaries

- REST and MCP submission/status share `src/ReviewForge.Service/Api/RunSubmissionService.cs`.
  Preserve that single path. See [client contracts](docs/api.md) for routes and tool signatures.
- `/mcp` uses `Security/ApiKeyMiddleware.cs` on its route branch because endpoint filters
  cannot guard the raw transport. `ApiKeyGate` keeps key checks consistent; query-key auth
  is scoped to MCP. MCP uses the status rate-limit policy.
- Keep API-key-only discovery/Resolve/MCP separate from dashboard-session routes. Every
  cookie-authenticated POST requires antiforgery validation. Do not trust client head SHAs.
- Queue capacity is fixed at 100. `RunTracker` is bounded (24 hours, 10k entries), with sticky
  terminal states and queue/store read-through. It is not durable completion evidence.
- Run exactly one Service instance per database. Preserve attempt-token fencing and the
  independent completion-marker rule, including when diagnostics fail or expire.

## Deployment changes

Preserve the Docker multi-stage restore cache and non-root uid 1654. LibGit2Sharp/SQLite
bundle their native dependencies; do not add a `git` CLI requirement. Keep the read-only
rootfs, `/tmp` tmpfs, dropped capabilities, `no-new-privileges`, and loopback-bound default.
Runtime secrets, TLS material, and private TOML must stay out of the build context.

Codex must remain a writable directory mount for atomic rotation. TLS files stay read-only
and readable by uid 1654. The `/health` check validates the CA and localhost hostname; never
bypass verification. There is one HTTPS origin at port 9090 for Service/CLI/browser/MCP.
Do not add proxy-header trust or multi-instance support as incidental deployment cleanup.
See [deployment/storage](docs/operations.md) and [HTTPS limitations](docs/dashboard.md#https-and-deployment)
for operator procedures and release-validation gaps.

## Finding identity

`DedupeKey` combines rule ID, file, and normalized snippet without line numbers. Preserve
shift-proof identity across force-pushes and the bot thread's key property. Matching keys
are correlation hints, not proof that a fresh finding is already covered by a discussion.

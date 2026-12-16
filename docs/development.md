# Develop ReviewForge

For contributors changing the Service, pipelines, adapters, or prompts. Read
[AGENTS.md](../AGENTS.md) before editing; it owns the repository's mandatory constraints.
For deployment tasks, use [operations](operations.md).

## Repository map

```text
src/
  ReviewForge.Core/             domain, pipelines, agent loop, ports; no IO adapters or vendor SDKs
    Domain/                    review gates, classification, thread triage, finding identity models
    Analysis/                  diff/anchor analysis, homoglyph analysis, path safety
    Shared/Editing/            LineEditEngine and hash-anchored Resolve edits
    Reasoning/                 agent, read tools, prompts, RuleBook and JSON rule packs
    Templates/                 embedded Scriban prompts and PR comments
    AutoFix/                   deterministic suggestion fixers and applied-fix persistence
    Resolve/                   comment triage, writable planning, edits, push intents and recovery
    Workspaces/                mirrors, checkout leases, size/eviction policy
    Pipeline/                  review stages, comparison, comment formatting and diagnostics
    Ports/                     IO and provider interfaces
  ReviewForge.Infrastructure/   ADO, Git/LibGit2Sharp, chat/Codex, SQLite/EF Core, filesystem adapters
  ReviewForge.Service/          ASP.NET host, API/MCP, Blazor dashboard, security, queue workers, DI
  ReviewForge.AppHost/          Aspire development orchestration and telemetry dashboard
  ReviewForge.Cli/              thin HTTP submit/status client
tests/
  ReviewForge.Testing/          shared hand-written fakes and ScriptedChatClient
  ReviewForge.Core.Tests/
  ReviewForge.Infrastructure.Tests/
  ReviewForge.Service.Tests/
  ReviewForge.Architecture.Tests/
```

Core depends on ports for IO. The deliberate path-containment and hash-edit direct-IO
exceptions are defined in AGENTS.md; do not extend them casually. Pipeline composition lives
in [PipelineDefinition.cs](../src/ReviewForge.Service/Pipelines/PipelineDefinition.cs), stage
construction in [StageCatalog.cs](../src/ReviewForge.Service/Pipelines/StageCatalog.cs), and
review behavior in the [review guide](reviews.md).

`ReviewContext` groups stage outputs under `Fetch`, `Repository`, `Classification`,
`Reasoning`, `Validation`, `AutoFix`, `Triage`, and `Published`. Resolve additionally initializes
`Resolve`; review runs leave it null. Repository preparation owns overlapping thread-refresh
and enrichment tasks and cancels/observes them when the context is disposed.

### Discovery responsibilities

`DiscoveryService` coordinates each sweep and publishes its completed report. The pure
`DiscoveryFilter` in Core selects the basic review route for both discovery and the dashboard;
verification affects pipeline composition, not routing. `DiscoveryCandidateEvaluator` reads
history and discussions without enqueueing or writing to the host. `DiscoveryRunScheduler`
owns claim/track/enqueue rollback and post-acceptance command acknowledgments. Its batch
budget is scoped to one sweep, as is the optional `DiscoveryWarmup` batch. Pending-intent
paging belongs to `ResolvePushRecoveryService` and runs before new-work eligibility checks.
Keep dashboard assessment read-only and advisory; it is not full scheduling authorization.

## Run locally

Use the SDK selected by [global.json](../global.json), currently .NET 11.0.100 with
`latestMajor` roll-forward. Configure ADO, API keys, model credentials, and HTTPS using the
[local setup](../README.md#run-it). Starting the service is not permission to submit a review
or Resolve run against a real PR.

```bash
dotnet build
dotnet run --project src/ReviewForge.Service
```

### Aspire

Aspire starts the Service with a separate telemetry dashboard. Set its three secret
parameters in local user-secrets storage; use actual values only in your private environment:

```bash
cd src/ReviewForge.AppHost
dotnet user-secrets set "Parameters:ado-pat" "<ado-pat>"
dotnet user-secrets set "Parameters:openai-api-key" "<openai-key>"
dotnet user-secrets set "Parameters:api-key" "<reviewforge-api-key>"
cd ../..
dotnet run --project src/ReviewForge.AppHost
```

The current AppHost declares all three parameters, even when Codex is selected. It supplies
them to the Service as environment variables. Do not commit credentials; user-secrets are
local development storage, not a production secret store. Values entered as arguments can
remain in shell history.

Trust the development certificate first. The Service uses `https://localhost:9090` directly;
do not start a second Service instance on that port. The telemetry-dashboard URL is printed
on startup. Aspire injects OTLP exporter variables; no collector endpoint is hardcoded.

AppHost does not currently override workspace or database paths: its scratch-directory
code is commented out. The shipped Service TOML uses `./work` and `./work/reviewforge.db`;
relative database paths resolve against the Service content root. Do not assume Aspire state
is disposable OS-temp storage. Private TOML/environment overrides can change effective paths.

## Tests and coverage

```bash
dotnet test
dotnet test tests/ReviewForge.Core.Tests -p:CollectCoverage=true
```

Use `-p:` in Bash to avoid Git Bash rewriting slash-prefixed MSBuild arguments. Tests use
xUnit and hand-written fakes, not a mocking framework. Shared doubles belong in
`ReviewForge.Testing`; use existing `ThrowOn*` knobs for failures. `ScriptedChatClient` drives
agent tool calls. Service tests use the real host through `WebApplicationFactory<Program>`
with fake ports in DI.

Each production-code test project enforces at least 95% line coverage on its own SUT assembly
across operating systems. Pure vendor wrappers such as `AdoPullRequestSource`,
`LibGit2SharpGitOps`, and `Program.cs` are excluded by design. Application logic is not.
Architecture tests validate assembly boundaries and deliberately have no coverage threshold.

Delete tests with the removed behavior. Do not preserve unused members or add assertion-free
tests to satisfy coverage. If a deletion drops coverage below the gate, add meaningful tests
for remaining uncovered behavior in the same change. A dependency-direction change also
requires an architecture-test change.

## Extend an existing seam

| Change | Seam and constraint |
|---|---|
| New PR host | Implement `IPullRequestSource`; leave pipeline behavior unchanged |
| New reasoning provider | Implement `IChatClientFactory`; no silent engine/provider fallback |
| Context enrichment | Implement `IContextEnricher` and register it in DI under its fail-safe contract |
| Review prompt | `Review:PromptOverridePath` supplies literal Markdown; it is never evaluated as Scriban |
| Embedded prompts/comments | Edit [text templates](../src/ReviewForge.Core/Templates/README.md); keep sanitization, budgets, and publication guards in C# |
| Rule definitions | Use embedded JSON packs or `Review:RuleSetsPath`; preserve retrieval guards and version/provenance discipline |
| SQLite schema | Add a migration through the [migration workflow](database-migrations.md); never edit applied schema resources |

Resolve triage/edit prompts are intentionally not externally overridable. Tool schemas remain
with their implementations. `DedupeKey` combines rule ID, file, and normalized snippet without
line numbers, preserving identity across shifted lines/force-pushes; bot thread properties
carry it.

Use Conventional Commits (`feat`, `fix`, `refactor`, `test`, and similar), imperative subject,
no trailing period. Test results establish implementation behavior; live-model quality and
browser/deployment checks remain separate evidence.

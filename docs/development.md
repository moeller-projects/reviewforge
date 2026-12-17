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

### Dev container

The initial target is VS Code with Docker on Linux, or VS Code opened **through WSL**
with the repository in its Linux filesystem. Install the VS Code Dev Containers extension
on the host, then choose **Dev Containers: Reopen in Container**. Docker Desktop's WSL
backend alone does not put a Windows-opened workspace inside WSL.

The development image pins a stable .NET 11 SDK image (including PowerShell) by digest
and installs Node 24, Aspire CLI and matching global EF tooling. The Node Feature implementation
is also pinned by the CLI-generated `devcontainer-lock.json`. Post-create performs a locked
restore and Release warning-as-error build; post-start creates/trusts the development
certificate. Neither step starts the Service or needs application credentials. Setup
failures stop the lifecycle command rather than silently skipping a prerequisite.

This is a development toolchain, not the production container. Production Dockerfile and
Compose security constraints are unchanged. No Docker socket, nested Docker daemon or
agent CLI is installed by this configuration. Rider and Codespaces are not yet validated;
in particular, Codespaces cannot reuse ordinary laptop bind mounts. Headless Podman validation
has exercised image build, lifecycle scripts, Linux gates, in-container Service/Aspire HTTPS,
and named-volume reuse by a fresh container. IDE forwarding and the fresh-clone **Reopen in
Container** workflow remain unverified. Native Windows Podman cold-start also stalled in the
Dev Containers CLI after creating the container; rerunning against that container completed
setup. See the [verification record](plans/dev-container-progress.md#podman-verification) for limits.

#### Private settings and credentials

The container selects `Development`, so private non-secret settings belong in the
Git-ignored `src/ReviewForge.Service/config.Development.toml`. Configure the real ADO
organization/project and an available model as described in [local setup](../README.md#run-it).
`Workspace__WorkDir` keeps checkout source outside the project so SDK globs cannot compile
reviewed repositories into the Service. A separate volume covers the shipped SQLite path
under `src/ReviewForge.Service/work`; changing database paths can bypass it. No global
connection-string override is set, so configuration tests can still select their fixture TOML.

For a plain Service run, either set `REVIEWFORGE_ADO_PAT`, `REVIEWFORGE_API_KEYS` and, for
the OpenAI provider, `OPENAI_API_KEY` privately in the container terminal, or export them
on the Linux/WSL host **before launching VS Code**. The configuration passes only those
credential variables through `remoteEnv`; restart VS Code after changing its host
process environment. Do not put credential values in `devcontainer.json`, TOML, dotfiles
committed to Git, or shell history. Do not dump the full container environment or configuration.
An unset host key does not enable unauthenticated access; API-key validation remains enabled.

For Aspire, configure all three `Parameters:*` user-secrets using the [Aspire workflow](#aspire)
inside the container. Its user-secrets directory is a private development-state volume,
not an encrypted secret store. The plain Service does not read AppHost user-secrets.
Do not share this volume or point the container at a deployed database.

For the shipped Codex provider, provision `/home/vscode/.codex/auth.json` privately inside
the container, or opt in to sharing host credentials:

1. On the Linux/WSL host, ensure `$HOME/.codex` exists and contains the intended credentials.
2. Add this entry to the local `mounts` array in `.devcontainer/devcontainer.json`, then
   rebuild the container. Keep this machine-specific customization out of commits:

   ```json
   "source=${localEnv:HOME}/.codex,target=/home/vscode/.codex,type=bind"
   ```

3. Check that the container user can write that directory without changing host ownership.
   Mount the **directory**, read-write, never just `auth.json`: refresh uses temporary-file
   creation and atomic replacement. Do not exercise a real token refresh merely as a setup test.

There is no host credential mount or host-directory creation in the default configuration.
A container-local Codex login is lost on rebuild unless you arrange private persistence.
Every process running as the developer user can access shared credentials; this is not
an isolation boundary for untrusted coding agents. Install optional agent CLIs per developer.

#### HTTPS and running

After supplying private configuration and credentials, start **one** launch path:

```bash
dotnet run --project src/ReviewForge.Service
# Or, after configuring AppHost user-secrets:
# dotnet run --project src/ReviewForge.AppHost
```

Ports 9090 (Service) and 17091 (Aspire dashboard) are explicitly forwarded as HTTPS.
VS Code requires those same local ports; stop a conflicting local instance rather than
silently accepting a different origin. Aspire's internal telemetry/resource-service ports
are not explicitly forwarded. Check readiness from a container terminal:

```bash
curl --fail --silent --show-error https://localhost:9090/health
```

`SSL_CERT_DIR` includes the generated certificate's OpenSSL trust directory. Post-start
also exports a public PEM for Node via `NODE_EXTRA_CA_CERTS`; Node's system-CA mode did
not accept the colon-separated directory list in validation. Trust errors must be fixed, not bypassed with
`curl -k`, disabled Node TLS verification, or ignored lifecycle failures.

The host browser has a separate trust store and may show a certificate warning. To trust
this container's certificate on the host, export **only the public certificate**, copy it
out, and import it using the host OS/browser's trust procedure:

```bash
dotnet dev-certs https --export-path /tmp/reviewforge-dev-ca.pem --format PEM
```

Do not export a private key for this step. Rebuilding can create a different certificate,
requiring host trust again. Reusing the host's PFX is not a supported mode yet; selecting
the same certificate for both Aspire and its Service still needs verification.

Starting the Service does not authorize real PR writes. The shipped TOML schedules
background discovery; private settings and retained queue rows can authorize work even
when your manual submission is a draft. Use an isolated test organization/repository,
check discovery/Resolve policy before adding live credentials, and never reuse production state.

#### Checks, persistence and reset

From the repository root inside the container:

```bash
bash .devcontainer/run-ci-checks.sh
```

This runs the Linux CI gate commands: locked restore, transitive vulnerability audit,
Node dashboard tests, Release warning-as-error build, and per-project tests with
`-p:CollectCoverage=true`. Failed test projects do not prevent the remaining projects
from running; the command fails if any test project or coverage threshold fails. It does
not reproduce GitHub artifact publishing or claim that Ubuntu 26.04 is CI's runner image.
Plain `dotnet test` and the collector-based `build-and-test.ps1` do not activate that
per-project MSBuild coverage gate on their own.

The configuration, lifecycle and gate scripts have a separate hermetic regression check,
also run by the Linux CI job:

```bash
bash .devcontainer/test.sh
```

It uses disposable command stubs, not real SDK installs, tests, network calls or credentials;
it cannot establish container runtime compatibility.

The workspace-scoped `reviewforge-nuget-<devcontainerId>` volume caches packages.
Checkouts and run artifacts live at
`/home/vscode/.local/share/reviewforge` in `reviewforge-work-<devcontainerId>`; SQLite uses
`src/ReviewForge.Service/work` in `reviewforge-db-<devcontainerId>`. AppHost secrets live in
`reviewforge-usersecrets-<devcontainerId>`. The identifier isolates
worktrees and remains stable across rebuilds. These named volumes are intended to survive
container recreation on the same Docker daemon, not deletion of that daemon or a Codespace.
Each workspace gets its own package cache, so different developer UIDs do not share package
directories. Changing UID within the same workspace still requires ownership migration;
setup does not recursively change existing files. Old shared `reviewforge-nuget` volumes
are left untouched; the first restore into a new workspace cache downloads packages again.
Run only one Service per database volume, including when switching between Service and AppHost.

A normal rebuild should retain these volumes. For a deliberate reset, stop the Service
and container, identify the exact workspace-scoped volume in Docker, and back up needed
data before approving its deletion. Deleting the database volume destroys local history;
deleting the work volume destroys checkouts and run artifacts. Deleting user-secrets
requires re-entering the Aspire parameters.
Never delete volumes by a broad prefix, or touch the opt-in host Codex directory during reset.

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

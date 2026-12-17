# Investigation: ReviewForge dev container proposal

## Question and boundary

Can the proposed configuration provide reproducible Linux development gates and HTTPS
Service/AppHost runs without changing production deployment or exposing credentials?

**The approach is viable, but the draft is not implementation-ready.** Its image tag,
state-volume location, CI-equivalence claim, dependency-update strategy, and cross-client
assumptions need correction. Certificate reuse needs a separate runtime proof.

Investigated on 2026-12-17 against clean checkout
`ab51505aa6cac1791075b4ec02c20176aa6a6b73`, exactly the proposal's baseline.
Evidence consists of repository inspection, public registry metadata and primary-source
HTTP requests. No container, build, tests, service, or credential refresh was executed.
The investigation itself changed only this note. The maintainer subsequently accepted the
recommendations; follow [the implementation ledger](dev-container-progress.md) for current status.

## Findings

### 1. The proposed image tag does not exist; usable .NET 11 images do

- MCR returned HTTP 404 for
  `mcr.microsoft.com/devcontainers/dotnet:dev-11.0-noble`.
- The published image variants list `11.0-resolute`, not `11.0-noble`.
  The stable `11.0-resolute` manifest was available, with index digest
  `sha256:e1ad6d87ed91afc347d9efd214531268f0f83bace13a9309ccdf162dd2876bf5`.
  Its Linux/amd64 image configuration advertises `DOTNET_SDK_VERSION=11.0.100`.
  The index contains both Linux/amd64 and Linux/arm64 images. This is metadata
  verification, not an observed `dotnet --version` execution.
- `dev-11.0-resolute` also exists; its amd64 configuration advertises SDK 11.0.101.
  Prefer a stable release tag, not the development image stream.
- `devcontainers/base:noble` exists. The official .NET Feature accepts explicit SDK
  versions, so the proposed Noble-plus-Feature alternative remains a candidate if
  Ubuntu 24.04 is a requirement. Its actual installation still needs a container run.
- `global.json` selects a minimum stable SDK with `latestMajor` roll-forward; it does
  not itself constrain the image to the 11.0.1xx feature band.

Sources: [global.json](../../global.json),
[published variants](https://github.com/devcontainers/images/blob/main/src/dotnet/manifest.json),
[MCR tags](https://mcr.microsoft.com/v2/devcontainers/dotnet/tags/list),
[stable manifest](https://mcr.microsoft.com/v2/devcontainers/dotnet/manifests/11.0-resolute),
[.NET Feature](https://github.com/devcontainers/features/blob/main/src/dotnet/devcontainer-feature.json).
Registry manifest requests used Docker/OCI manifest Accept headers.

**Implication:** choose the distro consciously. The available .NET 11 image is Ubuntu
26.04, not Noble. Running the same gates is a narrower claim than matching CI's OS image.

### 2. The state volume misses the default database location

The draft mounts `${containerWorkspaceFolder}/work`. The Service resolves relative SQLite
paths against its content root, so its shipped `./work/reviewforge.db` resolves under
`src/ReviewForge.Service/work`, not the repository-root mount. Workspace checkout paths
are separately normalized against the process working directory.

The smallest default-preserving correction is to mount the volume at
`${containerWorkspaceFolder}/src/ReviewForge.Service/work` and verify the checkout root
for both launch paths. Alternatively, explicitly set both workspace and database paths
to one absolute mounted directory. Fixed non-secret environment values are fine; the
original empty-value warning concerns optional host-variable pass-through.

Also replace the globally fixed `reviewforge-work` name with a container/workspace-scoped
name, for example `reviewforge-work-${devcontainerId}`. Otherwise separate clones or
worktrees on the same Docker daemon share a database and checkout pool. That conflicts
with the one-Service-per-database constraint. The specification defines `devcontainerId`
as unique and stable across rebuilds. Sharing a NuGet cache is a separate, reasonable choice.

Sources: [ServiceConfiguration.cs](../../src/ReviewForge.Service/Configuration/ServiceConfiguration.cs),
[config.toml](../../src/ReviewForge.Service/config.toml),
[RepoCheckoutPool.cs](../../src/ReviewForge.Core/Workspaces/RepoCheckoutPool.cs),
[development path contract](../development.md#aspire), [AGENTS.md](../../AGENTS.md),
[identifier specification](https://containers.dev/implementors/json_reference/#variables-in-devcontainerjson).

### 3. Plain `dotnet test` does not activate the advertised coverage gate

The production-code test projects define `Threshold=95`, but CI activates the
`coverlet.msbuild` driver with `-p:CollectCoverage=true`. The developer PowerShell script
uses the collector instead, without that MSBuild switch. It is useful for developer
feedback, but it is not an equivalent per-project threshold gate.

The actual CI checks also include a transitive package-vulnerability audit and a Release
warning-as-error build. The draft's post-create build is Debug without `-warnaserror`.
Either describe it as a fast readiness build or use the real gate; do not call it CI parity.

Acceptance should explicitly include:

- Locked solution restore.
- CI's transitive vulnerability-audit step, including its nonzero failure behavior.
- Release solution build with `--no-restore -warnaserror`.
- CI's per-project Release test invocations with `-p:CollectCoverage=true`, continuing
  through projects while preserving an overall nonzero exit on failure.
- Node dashboard tests.

Keep the architecture-test coverage exception. Do not use a historical test count as
proof that the same gates ran. There is no need to change the existing PowerShell script
as part of container setup if its different purpose is made explicit.

Sources: [ci.yml](../../.github/workflows/ci.yml),
[build-and-test.ps1](../../build-and-test.ps1),
[Service test project](../../tests/ReviewForge.Service.Tests/ReviewForge.Service.Tests.csproj),
[Core test project](../../tests/ReviewForge.Core.Tests/ReviewForge.Core.Tests.csproj),
[Infrastructure test project](../../tests/ReviewForge.Infrastructure.Tests/ReviewForge.Infrastructure.Tests.csproj).

### 4. Aspire 17.0.1 supports the proposed certificate command

The version-tagged Aspire source implements `certs trust`; its tests explicitly invoke
`certs trust --non-interactive` for Linux. It operates on ASP.NET Core HTTPS development
certificates, rather than inventing an unrelated Service certificate.

Use that command plus `SSL_CERT_DIR` as the starting point. Do not append `|| true`:
that conceals a failed HTTPS prerequisite. Aspire can report successful *partial* trust
on Linux, so command success alone is still insufficient: the real Service health request
must pass with certificate verification enabled.

The draft promises Node trust but configures neither `NODE_EXTRA_CA_CERTS` nor Node's
system-CA mode. With the chosen Node 24 runtime, `NODE_USE_SYSTEM_CA=1` is one documented
way to use OpenSSL trust directories on Linux; alternatively export a public PEM and set
`NODE_EXTRA_CA_CERTS` before starting Node. Do not point that variable at a directory or PFX.

Generated private certificates are not covered by the three proposed persistence volumes.
Do not promise a host-browser exception is a one-time event across rebuilds.

Sources: [Aspire 17.0.1 command](https://github.com/microsoft/aspire/blob/v17.0.1/src/Aspire.Cli/Commands/CertificatesTrustCommand.cs),
[17.0.1 tests](https://github.com/microsoft/aspire/blob/v17.0.1/tests/Aspire.Cli.Tests/Commands/CertificatesCommandTests.cs),
[17.0.1 certificate runner](https://github.com/microsoft/aspire/blob/v17.0.1/src/Aspire.Cli/Certificates/NativeCertificateToolRunner.cs),
[official dev-container template](https://github.com/microsoft/aspire-devcontainer/blob/main/.devcontainer/devcontainer.json),
[Node 24 certificate options](https://nodejs.org/docs/latest-v24.x/api/cli.html#node_use_system_ca1).

### 5. Host-certificate reuse is incomplete, especially through Aspire

`setup-dev-https.ps1` exports a PFX and public PEM and sets `REVIEWFORGE_TLS_*` variables.
It does not set the Kestrel variables proposed for container mode. Documentation must
translate the host path into the mounted container path and supply the password privately.
It must also add the mounted public certificate to the container's trust configuration.

Setting a PFX on the plain Service does not establish that the Aspire dashboard serves
that PFX. Aspire 17.0.1 also materializes Kestrel certificate configuration for project
resources. Its default callback preserves an explicit resource certificate selection,
but this is not proof that arbitrary inherited AppHost environment settings will select
the desired certificate for both servers.

Before advertising this mode, separately prove the served certificate identity and trust
for the plain Service, the AppHost dashboard, its Service resource, and the health client.
A browser check on Service port 9090 alone is insufficient.

Sources: [setup-dev-https.ps1](../../setup-dev-https.ps1),
[AppHost.cs](../../src/ReviewForge.AppHost/AppHost.cs),
[Aspire 17.0.1 project certificate configuration](https://github.com/microsoft/aspire/blob/v17.0.1/src/Aspire.Hosting/ProjectResourceBuilderExtensions.cs),
[certificate configuration documentation](https://aspire.dev/app-host/certificate-configuration/).
The last source is current documentation; the version-tagged source is authoritative here.

### 6. Empty credentials have different application-level behavior

- **ADO PAT:** missing and whitespace values are rejected by the adapter.
- **API keys:** missing, empty and whitespace values become an empty key list; an empty
  key is not enabled. Startup validation then fails unless the explicit development
  unauthenticated option is configured. Merely choosing the Development environment
  does not enable that option.
- **OpenAI key:** the factory checks only for `null`, so empty and missing values do not
  follow the same application-level path. Empty input reaches the credential constructor;
  the precise downstream SDK error was not tested. With the shipped Codex provider,
  that OpenAI client path is not the selected one.
- **AppHost:** still declares all three required secret parameters, including the OpenAI
  key when Codex is selected. Host `REVIEWFORGE_*` variables are not a substitute for
  the documented `Parameters:*` configuration.

Fresh clone to restore/build/test can be credential-free; fresh clone to authenticated
Service/AppHost startup cannot be zero-configuration under the current contracts.
Do not change authentication or provider behavior just to make container startup appear
frictionless.

Sources: [ADO adapter](../../src/ReviewForge.Infrastructure/Ado/AdoPullRequestSource.cs),
[API key registration](../../src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Security.cs),
[API key gate](../../src/ReviewForge.Service/Security/ApiKeyGate.cs),
[chat factory](../../src/ReviewForge.Infrastructure/Chat/ChatClientFactory.cs),
[AppHost](../../src/ReviewForge.AppHost/AppHost.cs).

### 7. VS Code, Rider and Codespaces need separate acceptance checks

The specification explicitly says Codespaces ignores ordinary bind mounts; `localEnv`
refers to its cloud host, not the contributor's laptop. Therefore the proposed Codex
bind mount cannot deliver laptop credentials in Codespaces. Use Codespaces secrets and
an in-container login/private credential directory there. Check that empty remoteEnv
substitution does not shadow a Codespaces-provided credential.

A POSIX `initializeCommand` executes on the host. Docker Desktop using a WSL backend does
not itself mean VS Code's initialization runs in a WSL shell; the repository must actually
be opened through WSL for that assumption to hold.

Rider's current documentation supports Features and lifecycle scripts, but says only
`label` is supported within port attributes. The VS Code `protocol` and auto-forwarding
settings are not a portable Rider contract. Explicitly forward the dashboard's 17091
port rather than relying solely on VS Code process auto-discovery. Keep internal OTLP
and resource-service ports private unless a demonstrated client needs them.

For exact localhost port promises, consider `requireLocalPort` on VS Code: its default
allows a conflicting local port to be silently remapped. Codespaces browser URLs instead
use `https://<codespace>-<port>.app.github.dev`; they are not local port 9090. Aspire has
Codespaces URL translation, but the fixed non-proxied resource still needs a runtime check.
Keep Codespaces ports private; do not introduce Service proxy-header trust incidentally.

The verified Aspire extension ID is `microsoft-aspire.aspire-vscode`.

Sources: [supporting-tool limitations](https://github.com/devcontainers/spec/blob/main/docs/specs/supporting-tools.md),
[lifecycle and port specification](https://containers.dev/implementors/json_reference/),
[Rider prerequisites](https://www.jetbrains.com/help/rider/Prerequisites_for_dev_containers.html),
[Codespaces secrets](https://docs.github.com/en/codespaces/managing-your-codespaces/managing-your-account-specific-secrets-for-github-codespaces),
[Codespaces ports](https://docs.github.com/en/codespaces/developing-in-a-codespace/forwarding-ports-in-your-codespace),
[Aspire Codespaces support](https://aspire.dev/get-started/github-codespaces/),
[extension declaration](https://github.com/microsoft/aspire-devcontainer-feature/blob/main/src/aspire/devcontainer-feature.json).

### 8. The proposed Dependabot image update does not work

The `devcontainers` ecosystem updates Features and their lockfile, not the JSON `image`
field. The Docker updater looks for Dockerfiles/Containerfiles or supported YAML;
adding a Docker entry for a directory containing only `devcontainer.json` does not
make that field maintainable by Dependabot.

Choose one of these materially different maintenance policies:

1. Keep image-based configuration and explicitly own manual base-image digest updates.
2. Add a minimal development-only Dockerfile containing a digest-pinned `FROM`; let the
   Docker ecosystem update it, and keep the `devcontainers` ecosystem for Features.

The second option is a valid reason for a Dockerfile even when no extra OS packages are
needed. It does not change the production Dockerfile. Configure the `devcontainers`
Dependabot entry at `/`, as GitHub specifies. Consider committing the Feature lockfile
if reproducible Feature implementation versions are part of the promise; language
version strings such as Node `24` still intentionally allow patch updates.

Sources: [supported ecosystems](https://docs.github.com/en/code-security/dependabot/ecosystems-supported-by-dependabot/supported-ecosystems-and-repositories),
[configuration directory rules](https://docs.github.com/en/code-security/reference/supply-chain-security/dependabot-options-reference#directories-or-directory),
[Dev Containers parser](https://github.com/dependabot/dependabot-core/blob/main/devcontainers/lib/dependabot/devcontainers/file_parser.rb),
[Docker fetcher](https://github.com/dependabot/dependabot-core/blob/main/docker/lib/dependabot/docker/file_fetcher.rb).

### 9. Credential and runtime safety need clearer limits

A mandatory writable laptop Codex mount grants every process running as the developer
user access to those credentials and permits refresh writes. Creating an empty host
folder fixes only a missing bind source, not missing credentials. Prefer making credential
sharing opt-in. Preserve directory-level read-write mounting when explicitly enabled;
never test rotation by consuming a contributor's real refresh token merely for setup proof.
Use disposable fixture files to establish atomic replace and permission behavior first.
`updateRemoteUserUID` is specified for Linux, not a universal ownership guarantee.

`remoteEnv` scopes secrets to the supporting tool's processes rather than Docker's global
container environment. This is useful, but not a security boundary or proof that every
client keeps secrets out of metadata and logs. Verify with a harmless sentinel secret,
not real credentials. Do not print an entire inspected environment or user-secrets file.

Finally, the shipped TOML enables periodic discovery with a 15-minute interval. A live
run using private settings is not inherently draft-only just because the planned manual
submission is a draft. Use an isolated test organization/repository and empty dev state;
verify effective discovery/Resolve settings and queue contents before supplying live
credentials. Do not attach this container to an existing deployment database.

Sources: [AGENTS.md](../../AGENTS.md),
[remoteEnv specification](https://containers.dev/implementors/json_reference/),
[shipped TOML](../../src/ReviewForge.Service/config.toml),
[discovery worker](../../src/ReviewForge.Service/Discovery/DiscoverySweepWorker.cs),
[discovery options](../../src/ReviewForge.Service/Discovery/DiscoveryOptions.cs).

## Recommendation and decisions

Use the smallest credential-free build/test container first, with no Docker daemon/socket
inside it. Keep production files untouched. Prefer a tiny development Dockerfile if
Dependabot-managed image digests are required. Fix state paths and scope the work volume;
make certificate setup fail visibly; run the actual CI gates before claiming parity.

Keep `DOTNET_ENVIRONMENT=Development`, while leaving API-key requirements intact. Keep
global `dotnet-ef` at the repository's current documented version for this change; a local
tool manifest is reasonable but can be a separate workflow change. Do not install agent
CLIs or add a new AGENTS.md rule when a development-guide section is sufficient.

Decisions for the maintainer, each with a recommended answer:

1. **Support matrix:** make VS Code on Linux/WSL the first supported target, with Rider
   and Codespaces explicitly unverified until separately exercised? **Recommend yes.**
   If all three are required at launch, expand the acceptance matrix now.
2. **Credential access:** make laptop Codex credential sharing opt-in instead of a mandatory
   mount and host initialization step? **Recommend yes.**
3. **Image maintenance:** allow a minimal `.devcontainer/Dockerfile` so Dependabot can
   actually maintain the digest? **Recommend yes.** If Ubuntu 24.04 is mandatory, use
   the Noble base plus a pinned .NET Feature rather than the available Resolute SDK image.
4. **Certificate scope:** ship container-generated certificates first and defer claiming
   supported host-certificate reuse until both Service and Aspire certificate selection
   are demonstrated? **Recommend yes.**

No implementation should begin until these support and credential decisions are confirmed.

## Remaining verification and acceptance changes

status: unverified
claim: The proposed environment meets its runtime and CI-parity acceptance criteria.
evidence:
- Repository inspection and public HTTP/registry metadata establish the corrections above,
  not runtime success. Docker is not installed/available on PATH in this session.
gaps:
- No restore, build, test, installer, or certificate command was run; those operations were
  not requested for execution.
- No Rider, Codespaces, browser-forwarding, or fixed non-proxied dashboard-link check.
- No certificate identity or trust check for either launch path or certificate mode.
- No volume ownership, restart/rebuild persistence, or two-worktree isolation check.
- No sentinel-secret metadata/log check or fixture-based atomic credential replacement.

When runtime verification is authorized, use the exact CI restore/audit/Release-build/
coverage-test/Node steps; test one Service at a time; check `/health` with certificate
validation enabled. Confirm effective paths and served certificate fingerprints, not
just process startup. A failing installer or trust command must remain visible.

For reset documentation, distinguish deleting a disposable container from deleting state
volumes. Deleting the work volume destroys SQLite history and checkouts; deleting the
user-secrets volume destroys stored development parameters. Back up needed data first,
name the exact workspace-scoped volume, and require explicit approval for each deletion.
Neither reset should touch the opt-in host Codex directory or production state.

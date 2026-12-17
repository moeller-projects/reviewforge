# Dev container implementation ledger

## Approved scope

The maintainer accepted the recommendations in
[the investigation](dev-container-investigation.md): VS Code on Linux/WSL first,
opt-in host Codex sharing, a development-only Dockerfile for digest updates, and
container-generated certificates. Rider, Codespaces and host-certificate reuse remain
unverified. Keep Development authentication intact, global EF tooling, and no nested Docker.

Implementation began in the harness-owned `chore/investigate-devcontainer-plan` worktree;
the publication branch is `feat/reproducible-devcontainer`.
The only pre-existing change was this session's investigation note; preserve it.
Production Dockerfile/Compose, application behavior and database schema are out of scope.

## Tasks

1. Container and lifecycle: implemented; inline static review completed.
2. Local CI-gate runner and hermetic shell regression checks: implemented and executed
   successfully on the host and in Podman. The Node trust regression was observed failing
   before the certificate-export fix, then passing afterward.
3. Dependency-update configuration, production-context exclusion and contributor docs:
   implemented; inline static review completed.
4. Static review and Podman verification: completed as described below. IDE integration
   and the fresh-clone Reopen workflow remain unverified.

## Rulings

- Use the published stable `11.0-resolute` image, whose registry metadata advertises
  SDK 11.0.100, rather than the nonexistent Noble SDK image. Pin its multi-platform
  digest. This reproduces the Linux gate commands, not CI's complete runner image.
- Keep checkouts outside the source tree using `Workspace__WorkDir` and the work volume.
  Mount a separate database volume at `src/ReviewForge.Service/work`, preserving the
  shipped SQLite path. Scope work, database and user-secrets volumes by `devcontainerId`;
  the review follow-up below also scopes the initially shared NuGet cache. Static review
  rejected a global connection-string override:
  it would override fixture TOML in `DesignTimeConfigurationTests.Factory_uses_environment_toml_and_anchors_relative_paths_without_creating_a_database`.
  Putting checkouts in the project instead would expose them to SDK source globs. One
  extra volume avoids both problems without application changes or test-environment cleanup.
- Add a small local gate runner instead of changing the existing PowerShell helper or
  refactoring cross-platform CI. Keep it aligned with the Linux CI gate commands.
- Inline execution; review is not independent. No delegates were requested.
- Static review found that Docker-created mount ancestors can also be root-owned.
  Ownership setup now includes those directory entries, without recursively traversing
  package caches or touching the optional Codex bind mount.
- Pin Node Feature 2.1.2 and retain the official CLI-generated Feature lockfile. Runtime
  verification showed the digest-pinned SDK image already includes PowerShell; remove its
  redundant Feature, which also added an unnecessary history volume. Node 24 intentionally
  allows runtime patch updates; this is not bit-for-bit image reproduction.
- Node 24.24.0 system-CA mode rejected the colon-separated `SSL_CERT_DIR` as one directory:
  curl verified HTTPS but Node failed with `DEPTH_ZERO_SELF_SIGNED_CERT`. Export a public
  development certificate after trust setup and use `NODE_EXTRA_CA_CERTS` instead. The
  actual PEM was checked to contain a certificate and no private key. Neither trust
  verification nor certificate export may fail silently.
- Defer the optional devcontainers/ci workflow until actual container acceptance can be
  exercised. Do not claim that syntax checks or command stubs prove runtime compatibility.

## Verification boundary

Initial implementation had only static checks. The maintainer subsequently requested
Podman verification, authorizing the necessary builds, setup, runtime probes and tests.
The evidence below supersedes the earlier unrun-verification status. No real credentials,
PR submissions, model calls or production state were used.

Observed static checks:

- `bash -n` parsed every new shell script.
- Python's standard JSON parser read `devcontainer.json`; referenced lifecycle files and
  the build context/Dockerfile exist. Local links in the changed development guide and
  investigation/ledger resolve to existing files.
- MCR returned the committed image-index digest; GHCR returned HTTP 200 for the pinned
  Feature revision. Podman later built the image and executed the Node Feature installer.
- `git diff --check` reported no whitespace errors. Production Dockerfile, Compose and
  application source files have no changes.

Final review: inline, not independent. No remaining application/configuration defect was
identified after the Node certificate fix. Platform/integration limits are recorded below.

## Podman verification

Environment: Windows Podman client 6.2.1, Linux/amd64 Podman server 6.1.4 in its existing
WSL machine; official Dev Containers CLI 0.93.0 run with native Node 24.24.0. The portable
Node download was checked against Node.js's published SHA-256 checksum. No repository
runtime dependency was added for this verification harness.

The CLI invocation used the current checkout, `--docker-path podman --buildkit never`,
`--mount-workspace-git-root false`, and an isolated `reviewforge.validation` label for the
corrected container. Host ADO/OpenAI/Service credential variables were explicitly removed
from the CLI environment. The Linux container runs the developer commands as `vscode`.

Observed successful checks, after the final runtime/configuration changes:

- Official CLI image build and `up` lifecycle setup: SDK 11.0.100, Aspire CLI 17.0.1,
  dotnet-ef 11.0.1, Node 24.24.0, and the base image's PowerShell 7.7.0. Locked restore,
  Release warning-as-error build and certificate trust/public export completed.
- `bash .devcontainer/test.sh`: passed on the host and inside the corrected container.
  The added public-export assertion first returned nonzero against the old startup script.
- `bash .devcontainer/run-ci-checks.sh`: exited zero inside the corrected container.
  Locked restore, transitive vulnerability audit, dashboard Node tests, Release build and
  all .NET test projects passed, including every applicable per-project coverage gate.
  Build reported no warnings or errors. No generated test counts are documented here.
- Plain Service: Release `dotnet run --no-build` started with disposable sentinel credentials,
  an intentionally nonexistent ADO organization/project, discovery disabled, and Resolve
  disabled. Both `curl --fail https://localhost:9090/health` and Node `fetch` succeeded
  with normal certificate validation.
- AppHost: the documented `dotnet run --project src/ReviewForge.AppHost` started its Service.
  curl and Node verified HTTPS responses from Service `/health` and dashboard port 17091.
  Required Aspire parameters were disposable environment sentinels, not live credentials.
- All four configured volume roots were writable as `vscode`. Marker files survived reuse
  in a newly created non-root container with the same mounts. Restart through CLI `up
  --expect-existing-container` reran certificate setup successfully and retained the markers,
  the SQLite database, and Node's extra CA.
- A harmless `remoteEnv` sentinel reached a non-root Node process. Inspection confirmed
  that its value was absent from container labels and the global container environment.
- Smoke processes and verification containers were stopped. Images, stopped containers
  and named volumes were retained for inspection; no existing user volumes were deleted.

Runtime discoveries and limits:

- Fresh native-Windows CLI `up` stalled after `podman run` started the container. This
  occurred with both Bun and native Node; Bun is not established as the cause. Repeating
  `up` against the existing running container completed lifecycle setup. Restarting an
  existing container also completed. Do not claim one-step Windows Podman cold-start or
  VS Code integration from these results; the CLI/platform handoff remains unresolved.
- Aspire 17.0.1's CLI-bundle run path selected Debug output even when invoked with outer
  `dotnet run --no-build --configuration Release`. That smoke invocation failed because
  only Release had been built. The documented unqualified `dotnet run --project ...`
  built Debug and passed; no upstream Aspire workaround was added to this repository.
- Host browser trust, IDE port forwarding/dashboard-link translation, Rider, Codespaces,
  native Linux/WSL editor startup, a fresh-clone IDE rebuild, and real Codex bind-mount
  refresh/ownership remain unverified. Host-PFX reuse remains intentionally deferred.
- HTTPS probes ran inside the container. They do not prove host browser forwarding.
- Application startup logs can contain dashboard authentication tokens. Logs stayed local;
  diagnostic excerpts were sanitized rather than publishing raw AppHost startup logs.

## Review follow-up: cache isolation and CI regression checks

- F1: change the cache source to `reviewforge-nuget-${devcontainerId}`, preventing separate
  workspaces with different developer UIDs from reusing package directories owned by one
  another. Keep the existing directory-entry ownership setup; do not recursively chown
  another workspace's cache or delete the old shared volume. Changing UID within the same
  workspace still needs a separate ownership-migration policy, as documented in the guide.
- F2: run `bash .devcontainer/test.sh` as a Linux-only step immediately after CI checkout.
  This requires neither Docker nor SDK setup and remains separate from the gate runner
  that the regression harness itself exercises.
- Add a hermetic assertion requiring the NuGet mount to include `devcontainerId`. It
  failed against the shared-cache configuration and passed after the configuration fix;
  the complete hermetic suite also passed afterward.
- Targeted Podman verification used two distinct IDs substituted into the actual mount
  template and remapped the `vscode` UID to 1000 and 1001 in separate disposable containers.
  Each restored Newtonsoft.Json 13.0.3 and then 13.0.4 into its own cache with the expected
  file owner, without recursively changing cache contents. Both passed. The old shared
  `reviewforge-nuget` volume was never mounted or modified by this check.
- Verification harness setup was corrected to send LF-only stdin from Windows and retain
  the `vscode` home when remapping UID, matching the intended container-user model. Failed
  harness attempts did not modify repository code or the existing shared cache.
- The full application suite and fresh-clone IDE flow were not rerun for this follow-up;
  the earlier Podman evidence above predates the cache-source change. Execution of the
  new GitHub Actions step was not part of local verification. No existing user volumes
  were deleted.

#!/usr/bin/env bash
# Hermetic lifecycle/gate checks: no Docker, SDK, credentials or network required.
set -euo pipefail

source_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
grep -Fq 'source=reviewforge-nuget-${devcontainerId},target=/home/vscode/.nuget/packages,type=volume' "$source_dir/devcontainer.json" || {
    printf 'NuGet cache must be scoped to the dev container ID.\n' >&2
    exit 1
}
scratch="$(mktemp -d)"
trap 'rm -rf "$scratch"' EXIT
mkdir -p "$scratch/bin" "$scratch/repo/.devcontainer" "$scratch/repo/tests/First" "$scratch/repo/tests/Last"
cp "$source_dir/"{post-create,post-start,run-ci-checks}.sh "$scratch/repo/.devcontainer/"
export HOME="$scratch/home" CALLS="$scratch/calls" PATH="$scratch/bin:$PATH"
mkdir -p "$HOME"

cat > "$scratch/bin/stub" <<'STUB'
#!/usr/bin/env bash
set -euo pipefail
command="$(basename "$0")"
printf '%s %s\n' "$command" "$*" >> "$CALLS"
if [[ "$command $*" == *"${FAIL_MATCH:-NEVER_MATCH}"* ]]; then
    exit 23
fi
case "$command" in
    curl) printf '#!/usr/bin/env bash\nexit 0\n' > "${@: -1}" ;;
    dotnet)
        if [[ "$*" == 'tool list --global' && "${EF_INSTALLED:-0}" == 1 ]]; then
            printf 'dotnet-ef 11.0.1 dotnet-ef\n'
        elif [[ "$*" == *'--vulnerable'* && "${VULNERABLE:-0}" == 1 ]]; then
            printf 'Project has the following vulnerabilities\n'
        fi
        ;;
esac
STUB
chmod +x "$scratch/bin/stub"
for command in curl sudo aspire dotnet node pwsh; do
    ln -s stub "$scratch/bin/$command"
done

run() {
    : > "$CALLS"
    bash "$scratch/repo/.devcontainer/$1" > "$scratch/output" 2>&1
}
expect_failure() {
    if run "$1"; then
        printf 'Expected %s to fail\n' "$1" >&2
        exit 1
    fi
}
called() { grep -Fq -- "$1" "$CALLS"; }
not_called() { ! called "$1"; }

run post-create.sh
called "$HOME/.nuget $HOME/.nuget/packages"
called "$HOME/.microsoft $HOME/.microsoft/usersecrets"
called "$HOME/.local $HOME/.local/share $HOME/.local/share/reviewforge"
called "$scratch/repo/src/ReviewForge.Service/work"
called 'dotnet tool install --global dotnet-ef --version 11.0.1'
called 'dotnet restore ReviewForge.slnx --locked-mode'
called 'dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror'
EF_INSTALLED=1 run post-create.sh
called 'dotnet tool update --global dotnet-ef --version 11.0.1'
not_called 'dotnet tool install'
FAIL_MATCH='sudo chown' expect_failure post-create.sh
not_called 'curl '
FAIL_MATCH='curl ' expect_failure post-create.sh
not_called 'dotnet restore'
FAIL_MATCH='dotnet restore' expect_failure post-create.sh
not_called 'dotnet build'

run post-start.sh
called 'aspire certs trust --non-interactive'
called "dotnet dev-certs https --export-path $HOME/.aspnet/dev-certs/reviewforge.pem --format PEM"
FAIL_MATCH='aspire certs trust' expect_failure post-start.sh
not_called 'dotnet dev-certs'
FAIL_MATCH='dotnet dev-certs' expect_failure post-start.sh

run run-ci-checks.sh
called 'dotnet restore ReviewForge.slnx --locked-mode'
called 'dotnet list ReviewForge.slnx package --vulnerable --include-transitive'
called 'node --test'
called 'dotnet test tests/First/ --no-build --configuration Release -p:CollectCoverage=true'
called 'dotnet test tests/Last/ --no-build --configuration Release -p:CollectCoverage=true'

VULNERABLE=1 expect_failure run-ci-checks.sh
not_called 'dotnet build'
FAIL_MATCH='dotnet list' expect_failure run-ci-checks.sh
not_called 'dotnet build'
FAIL_MATCH='dotnet build' expect_failure run-ci-checks.sh
not_called 'dotnet test'
FAIL_MATCH='node --test' expect_failure run-ci-checks.sh
not_called 'dotnet test'
FAIL_MATCH='dotnet test tests/First/' expect_failure run-ci-checks.sh
called 'dotnet test tests/Last/'

printf 'Dev container lifecycle and gate checks passed.\n'

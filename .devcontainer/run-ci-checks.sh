#!/usr/bin/env bash
# Keep the gate commands aligned with .github/workflows/ci.yml (Linux).
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

# Match CI's audit output language, which its advisory detection relies on.
export DOTNET_CLI_UI_LANGUAGE=en-US

dotnet restore ReviewForge.slnx --locked-mode
audit_status=0
output="$(dotnet list ReviewForge.slnx package --vulnerable --include-transitive 2>&1)" || audit_status=$?
printf '%s\n' "$output"
if (( audit_status != 0 )); then
    exit "$audit_status"
fi
if grep -q 'has the following vulnerabilities' <<< "$output"; then
    printf 'Known-vulnerable packages detected.\n' >&2
    exit 1
fi

node --test tests/ReviewForge.Service.Tests/dashboard-*.test.mjs
dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror

failed=0
for proj in tests/*/; do
    name="$(basename "$proj")"
    dotnet test "$proj" --no-build --configuration Release \
        -p:CollectCoverage=true -p:CoverletOutputFormat=cobertura \
        -p:CoverletOutput="$PWD/CoverageResults/$name/" \
        --logger "trx;LogFileName=$name.trx" \
        --results-directory TestResults || failed=1
done
exit "$failed"

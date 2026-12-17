#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")/.."

ASPIRE_CLI_VERSION="17.0.1" # Keep aligned with ci.yml and Aspire.Hosting.AppHost.
DOTNET_EF_VERSION="11.0.1" # Keep aligned with EF packages in Directory.Packages.props.

# Docker may create root-owned mount parents; do not walk populated package caches.
sudo chown "$(id -u):$(id -g)" \
    "$HOME/.nuget" "$HOME/.nuget/packages" \
    "$HOME/.microsoft" "$HOME/.microsoft/usersecrets" \
    "$HOME/.local" "$HOME/.local/share" "$HOME/.local/share/reviewforge" \
    "$PWD/src/ReviewForge.Service/work"

installer="$(mktemp)"
trap 'rm -f "$installer"' EXIT
curl -fsSL https://aspire.dev/install.sh --output "$installer"
bash "$installer" --version "$ASPIRE_CLI_VERSION"

tools="$(dotnet tool list --global)"
if grep -q '^dotnet-ef[[:space:]]' <<< "$tools"; then
    dotnet tool update --global dotnet-ef --version "$DOTNET_EF_VERSION"
else
    dotnet tool install --global dotnet-ef --version "$DOTNET_EF_VERSION"
fi

dotnet --info
aspire --version
node --version
pwsh --version
dotnet restore ReviewForge.slnx --locked-mode
dotnet build ReviewForge.slnx --no-restore --configuration Release -warnaserror

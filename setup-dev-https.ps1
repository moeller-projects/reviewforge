<#
.SYNOPSIS
Trust the .NET development HTTPS certificate and export it for Docker Compose and Pi.
.DESCRIPTION
Run .\setup-dev-https.ps1, then start Aspire or Pi from the same PowerShell session.
Aspire uses the .NET development certificate automatically. Restart Pi after setup
so it reads NODE_EXTRA_CA_CERTS. Environment variables are session-only.
Exports stay outside the repository; keep the PFX private. Development use only.
#>

$ErrorActionPreference = 'Stop'

$tlsDir = Join-Path $HOME '.reviewforge/tls'
New-Item -ItemType Directory -Force -Path $tlsDir | Out-Null

$pfx = Join-Path $tlsDir 'reviewforge.pfx'
$pem = Join-Path $tlsDir 'ca.pem'

dotnet dev-certs https --trust
if ($LASTEXITCODE -ne 0) { throw 'Certificate creation/trust failed.' }

if (-not $env:REVIEWFORGE_TLS_CERT_PASSWORD) {
    $env:REVIEWFORGE_TLS_CERT_PASSWORD = [Guid]::NewGuid().ToString('N')
}

# Docker Compose: certificate and private key.
dotnet dev-certs https --export-path $pfx `
    --password $env:REVIEWFORGE_TLS_CERT_PASSWORD
if ($LASTEXITCODE -ne 0) { throw 'PFX export failed.' }

# Pi: public certificate only.
dotnet dev-certs https --export-path $pem --format PEM
if ($LASTEXITCODE -ne 0) { throw 'Public PEM export failed.' }

if (-not (Test-Path -LiteralPath $pfx -PathType Leaf) -or
    -not (Test-Path -LiteralPath $pem -PathType Leaf)) {
    throw 'Expected certificate exports were not created.'
}

$env:REVIEWFORGE_TLS_CERT_PATH = $pfx
$env:REVIEWFORGE_TLS_CA_PATH = $pem
$env:NODE_EXTRA_CA_CERTS = $pem

Write-Host 'HTTPS configured for this PowerShell session.'
Write-Host 'Start Aspire with: dotnet run --project src/ReviewForge.AppHost'
Write-Host 'Restart Pi from this session to load certificate trust.'

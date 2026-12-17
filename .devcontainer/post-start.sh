#!/usr/bin/env bash
set -euo pipefail

# Trust failure must remain visible; host browsers have a separate trust store.
aspire certs trust --non-interactive

# Node treats SSL_CERT_DIR's colon-separated list as one path; give it a public PEM.
mkdir -p "$HOME/.aspnet/dev-certs"
dotnet dev-certs https --export-path "$HOME/.aspnet/dev-certs/reviewforge.pem" --format PEM

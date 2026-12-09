# ReviewForge (.NET)

Automated Azure DevOps pull-request review and opt-in comment resolution as a service,
built with .NET 11 and ASP.NET. Reviews inspect code and linked acceptance criteria,
retain findings for approval, and publish eligible findings through one guarded publisher.
Normal reviews can run configured, authorized fixes; explicit drafts never edit automatically.

## Run it

Install the .NET 11 SDK and configure the service's [TOML options](src/ReviewForge.Service/config.toml).
Supply secrets through the environment: `REVIEWFORGE_ADO_PAT`, `REVIEWFORGE_API_KEYS`,
and either `OPENAI_API_KEY` for OpenAI or an owner-only `~/.codex` directory containing
Codex OAuth `auth.json`. Never put credentials in checked-in configuration.

```bash
dotnet dev-certs https --trust
dotnet run --project src/ReviewForge.Service
```

Open **https://localhost:9090/** and sign in with a configured API key. Start with a
read-only **Draft** review (requires `VerifyFindings:Enabled=true`); publication is a
separate action. **Normal** review can publish and run authorized fixes. Both modes
retain their claim, head and authorization safeguards.

For containers, configure runtime TLS certificates and CA trust first; never disable
certificate verification. See the [HTTPS and deployment guide](docs/dashboard.md#https-and-deployment).
Do not run Aspire and a standalone Service on port 9090 concurrently.

<a id="configuration"></a>

## Guides

- [Configuration and compatibility](docs/operations.md#configuration-and-compatibility) and [API docs](docs/operations.md#api-mcp-and-dashboard).
- [Operations](docs/operations.md): REST/MCP, configuration, discovery, storage, Docker and verification.
- [Architecture and contract tests](docs/architecture.md): publication, approval, recovery and fix boundaries.
- [Configuration audit](docs/configuration-audit.md): active settings retained; no removals approved.
- [Review dashboard](docs/dashboard.md): sessions, approval, publication, API and deployment gaps.
- [SQLite migrations](docs/database-migrations.md): tooling, backups and recovery.
- [Prompt-policy audit](docs/review-prompt-audit.md) and [evaluation guide](docs/review-policy-evaluation.md).
- [Embedded prompts and comments](src/ReviewForge.Core/Templates/README.md).
- [Contributor instructions](AGENTS.md): layout, conventions and mandatory coverage gates.

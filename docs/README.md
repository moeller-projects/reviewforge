# ReviewForge documentation

Choose the guide for the task you need to complete. Start with the [repository README](../README.md)
if you have not configured a local service.

## Use ReviewForge

For PR authors and reviewers who want a review without changing the service:

| Task | Read |
|---|---|
| Start a draft, inspect evidence, approve findings, or publish them | [Review dashboard](dashboard.md#start-inspect-and-decide) |
| Understand normal reviews, drafts, verification, duplicates, and suggestions | [Review behavior](reviews.md) |
| Inspect supporting code from other organization repositories | [Cross-repository context](reviews.md#cross-repository-context) |
| Submit requests from a script, CLI, or agent-chat client | [API, CLI, and MCP](api.md) |
| Understand what `/resolve` can change and who may request it | [Autonomous resolution](resolution.md) |

## Operate a deployment

For the person responsible for credentials, data, and external writes:

| Task | Read |
|---|---|
| Configure providers, model tiers, limits, and authorization | [Configuration reference](configuration.md) |
| Deploy HTTPS and configure client trust | [HTTPS and deployment](dashboard.md#https-and-deployment) |
| Set up discovery, storage, monitoring, and restart recovery | [Operations](operations.md) |
| Opt in to sensitive, local-only agent session-history files | [Local agent traces](operations.md#local-agent-traces) and [settings](configuration.md#local-agent-traces) |
| Enable code editing or investigate an uncertain push | [Resolution rollout and recovery](resolution.md) |
| Create or upgrade the database | [SQLite migrations](database-migrations.md) |
| Inspect retained metadata from older executions | [Legacy model-call profiling](model-profiling.md) |

Run one Service instance per database. This revision requires a fresh-database deployment;
read the migration guide before pointing it at existing data. Normal reviews can post comments
and change votes. Resolve can push commits when enabled.

## Change the implementation

For contributors and coding agents:

- [Development](development.md): project layout, local workflow, tests, and extension seams.
- [Dev container](development.md#dev-container): VS Code/Linux-WSL toolchain, HTTPS, credentials, and state.
- [Large-component refactoring analysis](plans/large-component-refactoring-draft.md): source-backed candidates and safety constraints.
- [Refactoring execution plan](plans/large-component-refactoring-execution.md) and [ledger](plans/large-component-refactoring-progress.md): ten implemented candidate layers, static reviews, and passing integrated Windows build/test evidence.
- [AGENTS.md](../AGENTS.md): mandatory repository constraints for coding agents.
- [Text templates](../src/ReviewForge.Core/Templates/README.md): embedded prompts and comments.
- [Review-policy evaluation](review-policy-evaluation.md): synthetic cases and live-model evaluation gates.
- [Review-quality tools](../tools/review-quality/README.md): offline reports and isolated draft evaluation.

## Historical material

These files record earlier decisions and verification. They are not setup instructions or
proof that the current checkout passed the same checks:

| Record | Scope |
|---|---|
| [Prompt-policy audit](review-prompt-audit.md) | Baseline risks and remediation mapping; findings describe commit `474a0d9` |
| [Configuration simplification plan](plans/configuration-simplification.md) | Original research, including settings subsequently renamed or removed |
| [Configuration execution ledger](plans/configuration-simplification-progress.md) | Implementation decisions and checks from that work |
| [Finding likelihood ledger](plans/2026-12-08-finding-plausibility-progress.md) | Current informational design and superseded routing history |

## Verification boundaries

Source-backed documentation does not establish live model quality, Azure DevOps behavior at
organization scale, or deployed browser/TLS behavior. The [dashboard release checks](dashboard.md#restart-and-release-limitations)
and [policy evaluation gates](review-policy-evaluation.md#deployment-and-remaining-gates) identify
those gaps. Follow the [configuration reference](configuration.md) for current option names,
not examples embedded in historical plans.

# Configuration simplification: historical plan

For maintainers tracing configuration decisions. Implementation is recorded in the
[execution ledger](configuration-simplification-progress.md). This plan preserves the original
research and proposed rollout; it is not a current deployment recipe. Examples below contain
budget and iteration settings subsequently removed or renamed. Use the
[current configuration reference](../configuration.md) for supported names and defaults.

The approved scope added grouped model specifications and independent tier effort, then
removed all legacy model/effort aliases and request-effort fallbacks. Grouped Full/Fast paths
are the only supported model configuration; this supersedes compatibility assumptions in
the original baseline below.

## Decision and scope

Keep both the repository config and the production override small and informative. Omit settings that use code defaults, retain supported TOML and environment overrides, and remove retired entries. Preserve existing effective production behavior where the current code still supports it. Do not remove resource safeguards or change global defaults merely to shorten a file.

This report compares the supplied production configuration with this checkout, not with the unknown deployed binary or its environment. A configuration that works on an older deployment is not proof it works on this revision.

## 1. Research findings

### Use scenario-based groups, not a global bucket of limits

Microsoft recommends strongly typed groups of related settings, isolated by scenario for encapsulation and separation of concerns. The existing Review, Resolve, VerifyFindings, AutoFix, Discovery, Workspace, and Persistence sections already follow this pattern. Similar names do not imply shared semantics: Review.MaxIterations controls tool-loop iterations, Resolve.FixPassMaxIterations bounds edits, and verification has independent settings.

Recommendation: retain existing paths. Do not introduce global Limits, Advanced, Performance, or Features sections, or move every Enabled flag into one section. Those changes add migration and precedence problems without removing any settings.

Sources:
- https://learn.microsoft.com/aspnet/core/fundamentals/configuration/options
- src/ReviewForge.Service/Reviews/ReviewOptions.cs
- src/ReviewForge.Service/Resolutions/ResolveOptions.cs
- src/ReviewForge.Core/Pipeline/VerifyFindingsOptions.cs
- src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs

### Small files do not require a smaller override API

Options already initialize defaults in code. Removing a matching TOML value leaves the supported key available. Existing environment keys remain unchanged, for example Review__MaxIterations=40 or Workspace__Checkout__MaxTotalBytes=42949672960. No new configuration package or internal constants are needed for this cleanup.

Current precedence among the explicitly added sources is base TOML, environment-specific TOML, environment variables, then command-line arguments. Code defaults apply when a property is not configured. The host may also have earlier default configuration sources; this cleanup should preserve the existing builder rather than replace it.

Sources:
- https://learn.microsoft.com/aspnet/core/fundamentals/configuration/
- src/ReviewForge.Service/Configuration/ServiceConfiguration.cs
- src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
- tests/ReviewForge.Service.Tests/DesignTimeConfigurationTests.cs

### Arrays need explicit migration checks

Configuration arrays use indexed keys, and provider precedence is per key, not an unconditional replacement of an entire section or array. Do not promise that setting AllowedCommenters__0 alone removes the remaining commenters from a lower-precedence file. Use one authoritative source for security allowlists where possible and test actual composition with the installed TOML provider and binder.

Sources:
- https://learn.microsoft.com/aspnet/core/fundamentals/configuration/#bind-an-array
- src/ReviewForge.Service/Configuration/ServiceConfiguration.cs

### File reload does not mean all settings are live

The TOML providers request reload-on-change, but application options are commonly consumed through IOptions<T> and captured singleton values. Reasoning options also bind to a normalized in-memory configuration snapshot. Document service restart as required for these application changes rather than promising full hot reload. Logging has its own framework behavior and should not be generalized to all application settings.

Sources:
- src/ReviewForge.Service/Configuration/ServiceConfiguration.cs
- src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
- src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
- src/ReviewForge.Service/Pipelines/StageCatalog.cs
- https://learn.microsoft.com/aspnet/core/fundamentals/configuration/options

## 2. Production compatibility findings

### Remove retired entries; do not migrate them into new groups

| Entry | Current checkout behavior / action |
|---|---|
| SessionTranscripts.Enabled | No supported option; new executions do not record transcripts. Remove the section. |
| Persistence.QueueMode | No supported property; the queue is durable SQLite. Remove, and document that Memory is not selectable. |
| Review.SkillDirectories | No supported property on ReviewOptions. Remove; do not silently substitute rule packs or prompt overrides, which have different semantics. |
| AutoFix.PublishMode | Retired pushed-fix behavior; review auto-fixes publish suggestions only. Remove. |
| AutoFix.CommitGranularity | Not a current AutoFix option. Remove. |
| AutoFix.EnableThreadFixCommands | Retired; /fixit is inert. Remove. |
| AutoFix.FixPassMaxIterations | Not a current AutoFix option. Remove; Resolve has its own edit-pass option. |
| AutoFix.CommitAuthorName / CommitAuthorEmail | Not read from AutoFix. Move the intended identity explicitly into Resolve. |

Evidence: AutoFixOptions.cs, ReviewOptions.cs, PersistenceOptions.cs, ResolveOptions.cs; README sections Configuration and Auto-fix; AGENTS.md rules 8–9; OptionsValidationTests.Push_credentials_bind_identity_from_resolve_options.

### Resolve startup blocker

Resolve.Enabled=true requires AllowedAuthors and a nonblank CommitAuthorName and CommitAuthorEmail under Resolve. The supplied TOML only has identity under AutoFix. Unless environment variables or another provider supply Resolve identity, this checkout rejects that configuration. This is a migration blocker, not cosmetic cleanup.

Keep the supplied intended bot identity under Resolve in the private production file. Never infer it from obsolete AutoFix keys at runtime.

Evidence: ServiceCollectionExtensions.Options.cs and OptionsValidationTests.Resolve_enabled_requires_identity_in_resolve_section.

### AutoFix currently has no eligible rules in the supplied file

AllowedRuleIds=[] and AllowAllRules=false select no deterministic rules, even with Enabled=true. Existing MaxFixesPerRun=50 does not change this. Preserve that policy in the conservative migration. Enabling all registered rules or selecting individual rules is a separate approved behavior change.

Evidence: src/ReviewForge.Core/Pipeline/Stages/AutoFixFindingsStage.cs.

### Two verifier options do not match their documented promises

MaxToolCalls is declared, bound, and checked for positive values, but source inspection found no runtime aggregate tool-call enforcement. MaxTokens is used as the context-compaction trigger in NativeReviewAgent, not as the documented aggregate input/output spending cap. TimeoutSeconds is used by VerifyFindingsStage to cancel the session; MaxIterations is supplied to function invocation.

Do not present MaxToolCalls=200 or MaxTokens=100000 as proven aggregate safety guarantees. Keep the existing paths during file cleanup; resolve the misleading contract in a separately tested change. Choose either actual enforcement or an explicit revised contract and migration; do not silently delete user overrides in this cleanup.

Evidence: src/ReviewForge.Core/Pipeline/VerifyFindingsOptions.cs; src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs; repository-wide references to MaxToolCalls and MaxTokens; src/ReviewForge.Core/Pipeline/Stages/VerifyFindingsStage.cs.

### Documentation and defaults disagree

README says Git.TargetedFetchEnabled defaults to true, but GitOptions has an uninitialized bool, so omission currently yields false. Keep true explicit in both configs and correct the documentation in this refactor. Making true the code default can be proposed separately; doing so changes behavior for other deployments that omit the key.

Evidence: README Configuration section and src/ReviewForge.Service/Configuration/GitOptions.cs.

### Database compatibility must be confirmed before rollout

The repository currently requires fresh databases for its retired pushed-fix migration. Do not treat upgrading an existing production database as part of this harmless file cleanup. Confirm deployed revision/schema and resolve the documented fresh-database constraint before deploying this checkout. Do not delete the production database to make the refactor work.

Evidence: README Configuration/Auto-fix sections, AGENTS.md rule 8, docs/database-migrations.md.

## 3. Grouped removal decisions

### A. Remove from both files when equal to defaults

Retain all supported option properties and validation.

- Ado.Retry: all three values.
- Workspace.Checkout: all six values in the supplied files.
- Persistence.JournalMode=Wal.
- Review: default context/iteration/diff/grep budgets, CleanRunVote=NoResponse, TrivialDiffSkipEnabled=true.
- Host.StaleShellMinutes=10.
- Api: all supplied values, including AllowUnauthenticatedForDevelopment=false. Authentication still remains required by default.
- ApiDocs.Title and Version.
- Resolve: MaxThreadsPerRun=10, MaxWritableFiles=8, FixPassMaxIterations=8, CommitGranularity=PerThread, VerifyTimeoutSeconds=600, TriageBatchSize=20.
- Discovery: AllowAllCreators=false, MaxEnqueuesPerSweep=20, MaxDegreeOfParallelism=4, WarmupConcurrency=2, WarmupEnabled=false, WarmupMaxPerSweep=5, FailureBackoffBase=30 minutes, FailureBackoffMax=8 hours.
- Reasoning.GovernorAcquireTimeoutSeconds=300.
- Default-valued false flags, empty allowlists, and disabled optional sections, unless a short visible feature toggle is intentionally retained as documentation.

### B. Remove from repository config only

The repository file can omit default-valued Persistence.Retention, Review.Enrichment, ApiDocs, AutoFix, Resolve, and VerifyFindings entirely. Document opt-in recipes elsewhere. Removing disabled Resolve's example identity does not break disabled operation, but enabling Resolve must then include a real identity.

Repository VerifyFindings currently overrides ContextLines=15, TimeoutSeconds=60, and MaxPromptChars=24000 while the feature is disabled. Recommendation: remove these latent overrides and use defaults when a user later enables verification. Call this out as a deliberate future opt-in behavior change, not as exact configuration equivalence for every possible environment overlay.

Keep repository paths, required ADO/provider/model values, URL, targeted-fetch opt-in, logging, and the explicit discovery schedule/filter if preserving current discovery behavior. Do not remove Discovery.SweepInterval as a duplicate: omission disables background discovery.

### C. Keep nondefault production policy and tuning

- ADO organization/project, model, workspace path, database connection.
- Retention: Days=3, MinRunsPerPr=3.
- Move production reasoning effort High to Reasoning.Models.Full.ReasoningEffort; retain Review.IncludeSuggestedFix=false.
- Review.Enrichment.SymbolUsageEnabled=true.
- Host.OtlpEnabled=true; ApiDocs.Enabled=true.
- Git.TargetedFetchEnabled=true.
- Resolve.Enabled=true, both allowlists, explicit identity, SetFixedStatus=true, DiscoveryEnabled=true, RequireCommand=true.
- AutoFix.Enabled=true, AllowedAuthors, MaxFixesPerRun=50. Empty rule policy can be omitted because it defaults empty/false. Do not describe this as enabled useful fixing without selecting rules.
- VerifyFindings.Enabled=true, MaxFindings=50, ContextLines=50, MaxToolCalls=200, MaxTokens=100000. Other supplied verifier values equal defaults and can go.
- Discovery.TargetBranches, Creators, SweepInterval=1 hour.
- Logging levels.

Review.AgentDebugLogging=true is nondefault but only emits breadcrumbs when its logging category also enables Debug. Keep it in the strict behavior-preserving draft; recommend removing it if this dormant diagnostic intent is no longer needed. Do not add a Debug logging category as part of cleanup.

### D. Capacity settings: retain production intent, remove only derivable values

Production Host.WorkerCount=4 and Git.MaxConcurrency=4 pin capacity independently of machine CPU. Keep both unless the operator explicitly wants auto-sizing.

Reasoning.MaxConcurrentRequests defaults to WorkerCount*2 when absent. With WorkerCount explicitly 4, remove MaxConcurrentRequests=8 without changing the present effective value. Document that it will now track future worker-count changes. Keep an explicit 8 if independent provider-capacity pinning is intentional.

For the repository config, retaining WorkerCount=4 and Git.MaxConcurrency=4 is the conservative first pass. Auto-sizing is already supported, but adopting it is a separate behavior choice rather than a duplicate-default deletion.

## 4. Proposed configuration layout

### Grouping recommendation

Keep Ado, Reasoning, Workspace, Persistence, Review, Git, Host, Api, ApiDocs, Resolve, AutoFix, VerifyFindings, Discovery, and Logging as supported sections even when many disappear from the files. The approved model-spec extension moves model/effort settings into Reasoning.Models.Full/Fast without compatibility aliases.

Do not merge authorization policies: discovery creators, resolve creators/commenters, and deterministic-fixer authors authorize different actions. Do not merge token/iteration budgets across agents. Existing nested groups Ado.Retry, Workspace.Checkout, Persistence.Retention, and Review.Enrichment are sufficient.

If a later project wants a truly smaller conceptual API, consider Review.Verification or renaming AutoFix to Suggestions, but neither is necessary here. They would require aliases, ambiguity handling, migration docs, and tests, so defer them.

### Repository file shape

Illustrative target, preserving existing required values, fixed capacities, logging, and discovery behavior:

```toml
Urls = "https://localhost:9090"

[Ado]
OrgUrl = "https://dev.azure.com/your-org"
Project = "Your.Project"

[Reasoning]
Provider = "openai-codex"

[Reasoning.Models.Full]
Model = "openai-codex:gpt-5.6-luna"

[Workspace]
WorkDir = "./work"

[Persistence]
StoreConnectionString = "Data Source=./work/reviewforge.db"

[Git]
MaxConcurrency = 4
TargetedFetchEnabled = true

[Host]
WorkerCount = 4

[Discovery]
Creators = ["00000000-0000-0000-0000-000000000000"]
SweepInterval = "00:15:00"

[Logging.LogLevel]
Default = "Information"
"ReviewForge.Core.Reasoning" = "Information"
"Microsoft.AspNetCore" = "Warning"
"Microsoft.Extensions.Http" = "Warning"
```

Add one short comment pointing to the configuration reference and explaining that omitted values use defaults and env keys use double underscores. TargetBranches can be omitted from this base file because its current value equals the code default. Keep the zero creator as a deliberate non-authorizing template value; replace it in a deployment, never broaden authorization automatically.

### Production file shape

Use ignored config.Production.toml (or the deployment's existing authoritative file), not a checked-in copy of organization-specific settings. This is a proposed shape, not an executable production artifact; bracketed placeholders must be replaced with supplied values.

```toml
Urls = "https://localhost:9090"

[Ado]
OrgUrl = "https://dev.azure.com/aveato"
Project = "Laekker.Kitchen"

[Reasoning]
Provider = "openai-codex"

[Reasoning.Models.Full]
Model = "openai-codex:gpt-6.2-sol"
ReasoningEffort = "High"

[Workspace]
WorkDir = "D:/review-pipeline"

[Persistence]
StoreConnectionString = "Data Source=D:/review-pipeline/reviewforge.db"

[Persistence.Retention]
Days = 3
MinRunsPerPr = 3

[Review]
IncludeSuggestedFix = false
AgentDebugLogging = true

[Review.Enrichment]
SymbolUsageEnabled = true

[Git]
MaxConcurrency = 4
TargetedFetchEnabled = true

[Host]
WorkerCount = 4
OtlpEnabled = true

[ApiDocs]
Enabled = true

[Resolve]
Enabled = true
AllowedAuthors = ["<existing creator ID>"]
AllowedCommenters = ["<all four existing commenter IDs>"]
CommitAuthorName = "Lukas von laekkerai.com[bot]"
CommitAuthorEmail = "lukas+bot@laekkerai.com"
SetFixedStatus = true
DiscoveryEnabled = true
RequireCommand = true

[AutoFix]
Enabled = true
AllowedAuthors = ["<existing creator ID>"]
MaxFixesPerRun = 50

[VerifyFindings]
Enabled = true
MaxFindings = 50
ContextLines = 50
MaxToolCalls = 200
MaxTokens = 100000

[Discovery]
TargetBranches = ["main", "master", "dev", "develop", "SystemService"]
Creators = ["<existing creator ID>"]
SweepInterval = "01:00:00"

[Logging.LogLevel]
Default = "Information"
"Microsoft.AspNetCore" = "Warning"
"Microsoft.Extensions.Http" = "Warning"
```

Keep URL explicit because service binding is deployment-relevant. The path slash normalization above is cosmetic; verify equivalent Windows path resolution before adopting it. If this file overlays the repository config, it inherits the repository's extra ReviewForge.Core.Reasoning=Information log level; explicitly set the desired value if that differs. Compare merged providers, not standalone files.

## 5. Detailed refactoring tasks

Estimates are rough focused implementation effort, not elapsed delivery promises. No implementation or test execution is authorized by this planning report.

### T1 — Establish the supported configuration contract (M; 2–4 hours; medium confidence)

Dependencies: none.

- Inventory every options class, initializer, post-configured default, required field, and direct IConfiguration lookup.
- Compare repository TOML and a sanitized production fixture with supported keys.
- Record effective scalar values and complete security arrays, including external environment/CLI inputs supplied by the operator.
- Preserve old production file as a private rollback artifact; do not commit it or dump its effective config, since other providers can contain secrets.
- Capture deployed revision, .NET version, database migration level, and the missing Resolve identity source.

Touched: configuration report/reference; tests/ReviewForge.Service.Tests/OptionsValidationTests.cs and configuration fixtures as needed.

Done when: all removed entries are classified as matching defaults, retired, or intentional behavior changes; startup blockers and unknown external overrides are explicit.

### T2 — Shrink the repository TOML (S; 1–2 hours; high confidence)

Dependencies: T1.

- Delete default-valued settings and disabled sections according to groups A/B.
- Keep existing defaults in options classes; do not replace overridable options with constants.
- Keep paths, required values, explicit capacity pins, targeted fetch, logging, and discovery schedule/filter.
- Add one concise reference comment, not a commented-out encyclopedia of options.
- Add tests proving representative removed values still bind to defaults and remain overridable.
- Explicitly approve removal of disabled verifier's three latent nondefault settings; otherwise retain them in a short section.

Touched: src/ReviewForge.Service/config.toml; service configuration/options tests.

Done when: normal startup configuration is unchanged except for the explicitly approved latent verifier differences; no supported key or environment path is removed.

### T3 — Produce the private production override (S; 1–2 hours; medium confidence)

Dependencies: T1; final merged comparison after T2.

- Prepare the exact minimal production file outside version control using original allowlist values, not placeholders.
- Remove retired entries and move intended commit identity into Resolve.
- Retain nondefault production values and capacity pins from group C/D.
- Preserve the no-rule AutoFix policy unless the operator separately approves selecting rules.
- Remove MaxConcurrentRequests=8 only with acknowledgement that it becomes derived from WorkerCount.
- Verify environment selection actually loads the file; do not leave Production inactive while editing config.Production.toml.

Done when: merged effective supported settings and authorized IDs match the intended production baseline, and Resolve identity passes startup validation. Differences caused by retired features are listed rather than represented as preserved functionality.

### T4 — Correct misleading configuration documentation (S/M; 2–4 hours; medium confidence)

Dependencies: T1; may run alongside T2/T3.

- Create docs/configuration.md as the reference for supported advanced keys, defaults, required conditions, units, and env examples.
- Keep code as the authoritative default source. Document detailed defaults once, not in two TOMLs plus several README tables.
- Add retired-key migration notes and the Resolve identity relocation.
- Correct Git.TargetedFetchEnabled's documented omitted default to false without changing runtime behavior.
- Correct broad hot-reload wording; require restart for application options.
- Distinguish context compaction thresholds, prompt truncation, iteration ceilings, session timeout, and currently unenforced aggregate verifier promises.
- Explain array overlay pitfalls and environment-over-command precedence accurately: CLI wins over environment.
- Update README configuration and discovery sections, optional-feature recipes, and any affected docker-compose or AppHost comments without rewriting unrelated deployment settings.

Done when: a user can find any supported override without restoring the large example file, and docs match source semantics.

### T5 — Add bounded retired-setting diagnostics (optional M; 2–4 hours; medium confidence)

Dependencies: T1; not required just to shorten files.

- Prefer a small explicit check for the known retired application key paths in the supplied config.
- Emit key names and migration instructions only, never raw values.
- Do not globally reject unknown framework/root keys: logging, Kestrel, authentication, and third-party providers own additional settings.
- If strict binding within owned sections is desired, first investigate its compatibility with normalized enums, custom secret handling, nested objects, and current tests. Do not enable it wholesale as incidental cleanup.
- Do not resurrect retired properties merely to make binding appear successful.

Done when: retired supplied keys are visible to operators without logging secrets; valid framework settings remain accepted. Decide warning versus error explicitly before implementation.

### T6 — Verification and controlled rollout (M; 2–4 hours; low confidence until production state is known)

Dependencies: T2, T3, T4; T5 only if selected.

Before execution, obtain authorization for builds/tests and production operations.

Automated acceptance cases:
1. Minimal repository TOML resolves defaults and required values.
2. Removed limits remain settable through TOML and environment variables.
3. Precedence is base TOML < environment TOML < environment < CLI for representative scalar settings.
4. Arrays compose as observed with the real provider; no commenter/creator ID unexpectedly remains or disappears.
5. WorkerCount=4 implies request concurrency 8 when omitted; explicit request cap wins.
6. Existing Resolve identity and author validation still fails closed.
7. Disabled features remain disabled when sections are absent.
8. The approved latent verifier default changes are pinned explicitly.
9. Retired-key diagnostics, if added, contain key names but no values.
10. Relative DB paths remain anchored correctly; Windows paths retain their intended target.

When authorized, run:
- dotnet build
- dotnet test tests/ReviewForge.Service.Tests /p:CollectCoverage=true
- dotnet test (full suite and existing coverage gates)
- Any additional project-specific test commands required by changed production code.

A sanitized configuration test must resolve/start the options boundary without enqueuing reviews, calling a model, creating a production DB, fetching repositories, or publishing comments. No production config dump.

Rollout:
- Block on unresolved deployed-version/database compatibility; no implicit fresh-database replacement.
- Keep the exact previous deployed artifact and its matching private configuration for rollback.
- Deploy the config change separately from semantic budget changes; restart the service.
- Check health, startup validation, telemetry connectivity, queue recovery, and intended discovery policy before authorizing a test review or Resolve action.
- A real Resolve smoke test can push code; it needs separate approval and a safe designated PR.
- Configuration-only rollback restores the previous file with the same binary and restarts. Binary rollback must follow database compatibility rules; do not assume it is reversible across migrations.

Done when: authorized verification passes with >=95% required coverage, supported settings compare as intended, rollout checks pass, and no retired behavior is falsely promised.

## 6. Separate follow-up: verifier contract

Not a prerequisite to removing duplicate TOML entries, but important enough to track independently.

- Decide whether MaxToolCalls and MaxTokens must enforce the currently documented aggregate budgets or whether their API should be revised.
- If enforcing, use test-first coverage for tool turns, input/output accounting, missing usage, retries, repair calls, cancellation, and visible exhaustion failures. Do not add a fallback provider or silently pass partial verification as success.
- If revising/removing, specify renamed semantics and a deliberate migration for old TOML/env keys. Never keep a safety-looking no-op silently.
- Keep Review.MaxContextTokens documented as compaction, not spend, regardless of that decision.

No honest estimate before the chosen contract and existing agent-wrapper seam are inspected in detail.

## 7. Dependencies, decisions, and risk

Critical path: T1 -> T2/T3 -> T6. T4 is required before handoff; T5 is optional. Verifier enforcement is a separate behavior change.

Decisions recommended for approval:
1. Keep all existing supported key paths and code defaults.
2. Keep fixed production worker/git capacity; derive model concurrency from pinned worker count.
3. Remove disabled repository verifier overrides and use defaults at future opt-in.
4. Preserve current no-rule AutoFix policy; do not accidentally enable rule publication.
5. Move intended bot identity to Resolve.
6. Use a private environment override plus one public configuration reference; do not commit the supplied production configuration.

Unverified / blockers:
- Actual production revision, environment variables, command line, and environment name.
- Whether Resolve identity already exists outside the supplied file.
- Existing database compatibility with this checkout's fresh-database requirement.
- Model availability and provider-specific effort support; not checked and not needed for file cleanup.
- Exact array composition with installed providers; source/docs indicate the risk, execution is pending.
- Runtime adequacy of the existing budgets under actual production load.

Risk summary: low for removing values equal to defaults; high for accidentally changing authorization arrays, assuming retired features still work, or deploying this revision against an incompatible production database. No builds, tests, network/provider calls, deployment, or destructive operations were performed for this report.

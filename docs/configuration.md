# Configuration reference

For operators configuring a deployment and contributors changing option contracts.
Use [local setup](../README.md#run-it) for a first launch,
[operations](operations.md) for deployment/storage, and [resolution](resolution.md) before
allowing code edits. This page lists supported settings and migrations from retired names.

Keep `src/ReviewForge.Service/config.toml` small: required connection/model settings,
deployment choices, and intentional deviations from defaults. Omitted settings remain
supported through TOML, environment variables, and command-line arguments. Code defaults
in the linked options classes are authoritative; deleting a TOML entry does not remove a limit.

## Find a setting

- [Sources and overrides](#sources-and-overrides): precedence, restart, and authorization arrays.
- [Model specifications](#model-specifications): Full/Fast routing and effort inheritance.
- [Provider and capacity](#provider-and-capacity): worker, Git, and provider concurrency.
- [Storage and checkout lifecycle](#storage-and-checkout-lifecycle): paths, eviction, and retention.
- [Review](#review): reasoning, diff, and search controls.
- [Optional features](#optional-features): Resolve, suggestions, verification, and API docs.
- [Discovery, API, and historical cleanup](#discovery-api-and-historical-cleanup).
- [Retired production settings](#retired-production-settings).

## Sources and overrides

The service adds these sources in increasing priority after the host's default sources:

1. `config.toml` in the content root.
2. `config.{Environment}.toml` in the content root.
3. Environment variables.
4. Command-line arguments.

For example, `Review__MaxToolRounds=40` overrides `Review.MaxToolRounds` from TOML.
Environment variable names use `__` for each hierarchy separator. CLI keys use `:`,
for example `--Review:MaxToolRounds 40`. Use `DOTNET_ENVIRONMENT=Production` when starting
the service to select a private `config.Production.toml`; avoid conflicting host environment
settings. Environment-specific files are gitignored. They overlay the base file, not replace it.

Treat application option changes as requiring a service restart. TOML reload-on-change
is enabled at the provider, but options are commonly captured through `IOptions<T>` or
singletons; the normalized reasoning configuration is a snapshot. Logging follows its
own framework reload behavior.

Arrays use indexed configuration keys. A higher-priority `Resolve__AllowedCommenters__0`
does not necessarily clear indices 1–3 from a lower-priority file. Keep authorization
arrays in one authoritative source where possible, and inspect/test the complete merged
list before changing who can trigger actions. Do not dump effective configuration: it
may include secrets from environment providers.

## Model specifications

Use one provider and independently configured Full and Fast specifications:

```toml
[Reasoning]
Provider = "openai-codex"

[Reasoning.Models.Full]
Model = "openai-codex:your-review-model"
ReasoningEffort = "High"

[Reasoning.Models.Fast]
Model = "openai-codex:your-fast-model"
ReasoningEffort = "Low"
```

- Full supplies the required default model.
- Fast inherits its omitted model and effort independently from Full. To use the same
  model with less reasoning, configure only Fast's `ReasoningEffort`.
- Both tiers use the provider under `Reasoning`. When a distinct Fast model is provided,
  it must use the same routing prefix as Full. No alternative-provider fallback exists.
- Effort values are `None`, `Low`, `Medium`, `High`, and `ExtraHigh`. Omit effort to keep
  the inherited setting or, if none is configured, the provider default. `None` is an
  explicit setting, not inheritance. Providers/models may restrict effort support.
- Reasoning output defaults to `ReasoningOutput.Full` for both tiers, even when effort is
  omitted. This requests provider-exposed reasoning output; it does not expose private
  chain-of-thought or guarantee that every response includes readable reasoning.
- Request options, not separate transports, carry reasoning effort. Different effort
  alone does not require a separate client when the Fast model is omitted.
- Full reviews and Resolve triage use Full; follow-up reviews, verification, finding
  comparison, and edit passes use Fast. Model configuration does not reclassify runs or move
  stages between tiers.

Environment equivalents:

```text
Reasoning__Models__Full__Model=openai-codex:your-review-model
Reasoning__Models__Full__ReasoningEffort=High
Reasoning__Models__Fast__ReasoningEffort=Low
```

### Migrate old model settings

Only the grouped model specifications are supported. Move old TOML and environment
settings to these paths before upgrading:

| Removed key | Replacement |
|---|---|
| `Reasoning:Model` | `Reasoning:Models:Full:Model` |
| `Reasoning:FollowUpModel` | `Reasoning:Models:Fast:Model` |
| `Review:ReasoningEffort` | `Reasoning:Models:Full:ReasoningEffort` |

There are no compatibility aliases or legacy/request effort fallbacks. Old flat model
settings cannot satisfy the required Full model; old effort settings have no effect.
Fast inherits effort from Full unless its own effort is set. Tier configuration is
centralized in the chat factory, so callers such as finding comparison also receive it.

For environment variables, replace `:` with `__` in the replacement paths. Check every
configuration source: an old environment key no longer overrides a grouped file value.

## Advanced settings

The following supported settings need not appear in the small config. TimeSpan values
use .NET duration strings, for example `"00:00:00.500"` or `"3.00:00:00"`.

### Provider and capacity

| Section | Key | Omitted default / meaning |
|---|---|---|
| `Reasoning` | `CredentialPath` | `~/.codex/auth.json` for Codex OAuth; directory must permit atomic refresh writes |
| `Reasoning` | `MaxConcurrentRequests` | `Host.WorkerCount * 2`, shared across model tiers |
| `Reasoning` | `GovernorAcquireTimeoutSeconds` | 300; timeout visibly fails the run |
| `Host` | `WorkerCount` | CPU count / 2, clamped to 2–8 |
| `Host` | `StaleShellMinutes` | 10; startup recovery age |
| `Host` | `OtlpEnabled` | false; OTEL exporter endpoint environment variables can also enable export |
| `Git` | `MaxConcurrency` | CPU count / 2, clamped to 2–4 |
| `Git` | `TargetedFetchEnabled` | false in code; shipped config explicitly enables it |
| `Ado.Retry` | `MaxAttempts` | 5 |
| `Ado.Retry` | `BaseDelay` | 500 ms |
| `Ado.Retry` | `MaxDelay` | 30 seconds |

The shipped file pins worker and Git concurrency to 4. Remove those pins only if automatic
CPU-based sizing is intentional. A separately specified request cap remains independent
of the worker count.

Sources: [ChatProviderOptions](../src/ReviewForge.Infrastructure/Chat/ChatProviderOptions.cs),
[option registration](../src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs),
[retry policy](../src/ReviewForge.Infrastructure/Ado/TransientRetryPolicy.cs).

### Storage and checkout lifecycle

| Section | Key | Omitted default |
|---|---|---|
| `Workspace` | `WorkDir` | OS temp directory + `reviewforge`; shipped file uses `./work` |
| `Workspace.Checkout` | `Enabled` | true |
| `Workspace.Checkout` | `MaxAge` | 3 days |
| `Workspace.Checkout` | `PrivateMaxAgeMinutes` | 60 |
| `Workspace.Checkout` | `MaxCheckoutsPerRepo` | 10 |
| `Workspace.Checkout` | `SweepInterval` | 1 hour |
| `Workspace.Checkout` | `MaxTotalBytes` | 20 GiB; 0 disables only this disk budget |
| `Persistence` | `StoreConnectionString` | `Data Source=reviewforge.db`; shipped file explicitly uses `./work/reviewforge.db` |
| `Persistence` | `JournalMode` | `Wal`; `Delete` is supported for unsuitable filesystems |
| `Persistence.Retention` | `Days` | 30 |
| `Persistence.Retention` | `MinRunsPerPr` | 5 |

Relative database paths are anchored to the content root. Do not remove explicit production
paths just to shorten a file. Retention runs at the discovery-sweep tail, at most hourly;
it preserves the latest completed run, the configured minimum per PR, and incomplete push
intents, including confirmed pushes with pending announcements. It is not an unconditional
deletion deadline. The queue is durable SQLite, not selectable between memory and disk.
Run only one Service instance per database. See [storage and restart behavior](operations.md).

Sources: [WorkspaceOptions](../src/ReviewForge.Service/Configuration/WorkspaceOptions.cs),
[CheckoutEvictionOptions](../src/ReviewForge.Core/Workspaces/CheckoutEvictionOptions.cs),
[PersistenceOptions](../src/ReviewForge.Service/Configuration/PersistenceOptions.cs).

### Local agent traces

`AgentTrace` enables sensitive local JSON/Markdown snapshots after each owned agent pass.
It is independent of historical `ModelProfiling`; `SessionTranscripts.*` remains retired.

| Key under `AgentTrace` | Omitted default / validation |
|---|---|
| `Enabled` | false; disabled mode does no trace projection or directory access |
| `Directory` | unset; required absolute, dedicated private directory when enabled |
| `MaxPassBytes` | 8 MiB; 64 KiB–64 MiB combined JSON + Markdown per pass |
| `MaxTotalBytes` | 256 MiB; at least `MaxPassBytes`, at most 10 GiB |
| `RetentionDays` | 3; 1–30 days |

Restart after changes. Startup rejects paths overlapping the source tree, application/web
root, or workspace and verifies storage before workers start. With tracing enabled, linked
workspace/application/web-root paths or ancestors are rejected rather than relying on lexical
separation from their physical targets. Unix trace directories are
made owner-only; Windows requires an operator-restricted inherited ACL. Use a separate
service-owned directory outside the source/build context; shared untrusted directories
are unsupported. Runtime export failures warn without changing execution outcomes.

Traces contain allowed prompt/tool content and remain sensitive after best-effort
redaction. They are post-pass archival history, not exact per-call requests, live logs,
private model thoughts, or resumable sessions. Retention runs at enabled startup and
exports, not on an idle timer. See [operating local traces](operations.md#local-agent-traces)
for scope, reading, quotas, and cleanup limits.

Source: [AgentTraceOptions](../src/ReviewForge.Service/Configuration/AgentTraceOptions.cs).

### Review

| Key under `Review` | Omitted default / meaning |
|---|---|
| `CompactionTokenThreshold` | 150000; history-compaction trigger, not a hard context or aggregate spending cap |
| `MaxToolRounds` | 30; tool-call rounds per agent invocation, excluding retries and the final response request |
| `MaxDiffBytes` / `MaxDiffBytesPerFile` | 4194304 / 262144; diff collection budgets |
| `GrepMaxMs` / `GrepMaxLines` | 10000 / 200000 per Grep call |
| `CleanRunVote` | `NoResponse`; also `Approved`, `ApprovedWithSuggestions`, `None` |
| `IncludeSuggestedFix` | true; false hides suggested-fix prose, not actual deterministic suggestion blocks |
| `PublishSummary` | true; false omits normal-review summary threads without changing finding comments or votes; Resolve summaries are unaffected |
| `TrivialDiffSkipEnabled` | true |
| `AgentDebugLogging` | false; breadcrumbs also require the reasoning logging category at Debug |
| `PromptOverridePath` | unset; literal Markdown override for the review prompt only |
| `RuleSetsPath` | unset; rule-pack JSON override directory |
| `DiffExcludeGlobs` | unset; explicit values replace the default exclusion set |
| `Enrichment.SymbolUsageEnabled` | false |

Source: [ReviewOptions](../src/ReviewForge.Service/Reviews/ReviewOptions.cs).

### Optional features

| Section | Supported keys and omitted defaults |
|---|---|
| `Resolve` | `Enabled=false`, `AllowedAuthors=[]`, `AllowedCommenters=[]`, `CommitAuthorName`/`CommitAuthorEmail` unset, `MaxThreadsPerRun=10`, `MaxWritableFiles=8`, `FixPassMaxToolRounds=8`, `CommitGranularity=PerThread`, `SetFixedStatus=false`, `VerifyCommand` unset, `VerifyTimeoutSeconds=600`, `DiscoveryEnabled=false`, `RequireCommand=false`, `TriageBatchSize=20` |
| `AutoFix` | `Enabled=false`, `AllowedAuthors=[]`, `AllowedRuleIds=[]`, `AllowAllRules=false`, `MaxFixesPerRun=3` |
| `VerifyFindings` | `Enabled=false`, `ContextLines=20`, `MaxToolRounds=25`, `TimeoutSeconds=600` |
| `ApiDocs` | `Enabled=false`, `Title="reviewforge API"`, `Version="v1"` |
| `CrossRepository` | `Enabled=false`; opt-in organization-wide default-branch cache and read-only agent tools |

`CrossRepository:Enabled=true` (environment: `CrossRepository__Enabled=true`) authorizes
background downloads of every repository readable by the service identity across the configured
organization's projects. Initial synchronization does not block runs; discovery and default-branch
heads are checked hourly, independently of PR discovery settings. Changed heads are synchronized;
there is no push-age cutoff. Restart after changing this setting.

The cache lives under `Workspace:WorkDir/external-repositories`, outside ordinary checkout eviction.
It has **no disk budget or age-based eviction**; `Workspace.Checkout.MaxTotalBytes` does not apply.
Superseded snapshots are deleted after active tool calls finish; Git mirrors retain history.
Transient refresh failures allow explicitly stale reads without an age cutoff. Initial failures and
confirmed lost access are unavailable. See [cross-repository context](reviews.md#cross-repository-context)
and [cache operations](operations.md#cross-repository-cache) before enabling this private-code access.

Resolve requires allowed creators and commit identity when enabled. An empty commenter
list restricts requests to the PR creator; it does not authorize everyone. Verification
commands are argv arrays, not shell strings, and execute with service-account privileges;
see [Resolve rollout and recovery](resolution.md). `SetFixedStatus=true` applies only to
eligible bot-owned finding threads; it never authorizes closing human-authored threads.
`RequireCommand` filters new requests; previously deferred active threads may be collected
without a new command. `DiscoveryEnabled` controls automatic discovery/deferred retries,
not manual resolution submission.

AutoFix requires allowed authors and eligible registered rules. `Enabled=true` with
`AllowedRuleIds=[]` and `AllowAllRules=false` selects none. It publishes suggestions only;
Resolve is the sole code-edit/commit/push path.

`VerifyFindings:Enabled` controls only inclusion of the verification stage in normal and draft
reviews. Draft submission and discovery scheduling remain available when it is false. Model-generated
findings without verification remain unverified; draft publication still requires current-head human approval.
When enabled, draft verification retains its fail-closed error policy.

Verification has no separate aggregate tool-call, token or starting-prompt character budget.
Context compaction uses `Review:CompactionTokenThreshold`; tool-round and timeout controls remain active.
The removed `VerifyFindings:MaxToolCalls`, `MaxTokens` and `MaxPromptChars` keys have no effect
and should be deleted from local configuration and environment overrides.

All eligible findings are submitted for verification; there is no `VerifyFindings:MaxFindings` cap.
Enabling verification uses the code defaults above unless explicitly overridden.

Rename existing `Review:MaxContextTokens` overrides to `Review:CompactionTokenThreshold`
(including environment variables). The old key is no longer bound. Remove `Review:MaxDiffChars`
and `Review:MaxDiffCharsPerFile`: prompts retain the collected diff without a second truncation.
The `MaxDiffBytes` collection limits remain active.

Rename `Review:MaxIterations` and `VerifyFindings:MaxIterations` overrides to `MaxToolRounds`
in their respective sections, and `Resolve:FixPassMaxIterations` to `Resolve:FixPassMaxToolRounds`.
The old names are no longer bound. Each tool round can contain multiple tool calls. The SDK can
send an additional final-response request after the round allowance is exhausted. Transient
transport retries have their own maximum of three attempts per request; they do not consume tool
rounds. Verifier format repair starts a fresh invocation with a fresh round allowance, but shares
the stage timeout. These settings are loop protections, not aggregate request or spending caps.

Discussion comparison has no finding-count or prompt-character cap and sends one finding with all
eligible discussions intact per request. Provider context-window limits still apply; provider failures
remain visible and never authorize unchecked publication. Results are applied only after every
finding succeeds. Response validation retains the 16000-character response and 2000-character
rationale limits, strict schema, finding-key and thread-reference checks.
The comparison operation retains its shared 120-second deadline, including thread fetch and
sequential model requests. Draft comparison and selected publication return `comparison-timeout`
for internal cancellation or timeout, distinct from `comparison-unavailable` provider/storage
failures. Standalone comparison propagates caller cancellation. Selected publication preserves
structured prewrite failure outcomes and, after a write starts, unknown-publication reconciliation
rules. Timeout errors never authorize publication without
comparison or a blind retry of an ambiguous host write.

Sources: [ResolveOptions](../src/ReviewForge.Service/Resolutions/ResolveOptions.cs),
[AutoFixOptions](../src/ReviewForge.Core/AutoFix/AutoFixOptions.cs),
[VerifyFindingsOptions](../src/ReviewForge.Core/Pipeline/VerifyFindingsOptions.cs),
[CrossRepositoryOptions](../src/ReviewForge.Service/Configuration/CrossRepositoryOptions.cs),
[NativeReviewAgent](../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs).

### Discovery, API, and historical cleanup

| Section | Supported keys and omitted defaults |
|---|---|
| `Discovery` | `TargetBranches=["main","develop"]`, `Creators=[]`, `AllowAllCreators=false`, `SweepInterval` unset (background discovery disabled), `MaxEnqueuesPerSweep=20`, `MaxDegreeOfParallelism=4`, `WarmupConcurrency=2`, `WarmupEnabled=false`, `WarmupMaxPerSweep=5`, `FailureBackoffBase="00:30:00"`, `FailureBackoffMax="08:00:00"` |
| `Api` | `AllowUnauthenticatedForDevelopment=false`, `SubmitPermitLimit=10`, `SubmitWindowSeconds=60`, `StatusPermitLimit=600`, `StatusWindowSeconds=60` |
| `ModelProfiling` | `CleanupBatchSize=10`, `CleanupIntervalMinutes=60`; historical cleanup only, unrelated to opt-in local `AgentTrace` files |

The shipped discovery schedule is explicitly 15 minutes with a non-authorizing placeholder
creator. Production must supply the intended allowlist. Do not turn on `AllowAllCreators`
to bypass a configuration migration. To disable scheduled sweeps, remove/unset the interval
from every effective source; omitting it in a higher-priority file alone leaves the base
value in place. Optional-feature allowlists authorize different operations and remain separate.

`Discovery:Creators` selects creators for normal reviews. Other creators' relevant non-draft
PRs receive read-only draft reviews regardless of `VerifyFindings:Enabled`. Successful drafts
suppress repeat drafts at the same head without establishing ordinary-review coverage. `AllowAllCreators=true` selects normal reviews for every creator,
even when `Creators` is populated. Drafts never authorize Resolve or automatic publication.

`Ado.OrgUrl` and `Ado.Project` remain required. ADO PAT, API keys, and OpenAI credentials
come from `REVIEWFORGE_ADO_PAT`, `REVIEWFORGE_API_KEYS`, and `OPENAI_API_KEY`; do not move
secrets into TOML. `Api.Keys` cannot supply runtime keys. Keep development authentication
bypass off in production.

Sources: [DiscoveryOptions](../src/ReviewForge.Service/Discovery/DiscoveryOptions.cs),
[ApiKeyOptions](../src/ReviewForge.Service/Security/ApiKeyOptions.cs),
[ModelProfilingOptions](../src/ReviewForge.Service/Hosting/ModelProfilingOptions.cs).

## Retired production settings

Remove these entries; their presence does not restore the retired behavior:

| Old key | Migration |
|---|---|
| `SessionTranscripts.*` | Remove; no database/API transcript recording. Local files use the separate opt-in `AgentTrace` section |
| `Persistence.QueueMode` | Remove; queue is durable SQLite |
| `Review.SkillDirectories` | Remove; no equivalent skill-directory loading setting |
| `AutoFix.PublishMode`, `CommitGranularity`, `EnableThreadFixCommands`, `FixPassMaxIterations` | Remove; pushed review fixes and `/fixit` are retired |
| `AutoFix.CommitAuthorName`, `AutoFix.CommitAuthorEmail` | Put the intended identity explicitly under `Resolve` |

The removed model/effort names also require migration as listed above. Unknown obsolete
keys are not automatically diagnosed by this cleanup; use this migration
list and startup validation. No fallback engine or provider is introduced.

Before deploying a newer binary, resolve the existing fresh-database migration constraint
in [database migrations](database-migrations.md). Never delete a production database as
an incidental configuration cleanup. Keep the previous binary and its matching private
configuration for rollback; database migrations can prevent a simple binary rollback.

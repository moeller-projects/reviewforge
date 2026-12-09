# ReviewForge cleanup — stacked PR plan

Snapshot analysed: `moeller-projects-reviewforge` dump of 2026-12-07 (≈32k src LOC, ≈38k test LOC).

The plan is a stack of small PRs. Each PR must build, pass `dotnet test` with the existing
95% coverage gates, and be independently mergeable. These are acceptance requirements, not
verification results. PRs 01–07 include proposed diffs; PRs 04–07 also change dependencies or
runtime behavior and need regression tests. PRs 08–11 follow the confirmed scope below;
PR 09 also requires an approved design spike before implementation.

## Review status

Status: **ready for the next workflow**. The user confirmed the scope and decisions below.
This is plan approval, not evidence that the implementation works or permission to resume it
automatically. Implementation remains paused; sketch diffs still need adaptation to current code.

- PR 04: verify an exact compatible upstream package version and stateless encrypted-reasoning
  replay before replacing the adapter; preserve the 95% coverage gates.
- PR 06: fail closed on both a rejected queue renewal and a renewal exception; stop execution
  promptly rather than discovering a heartbeat failure only after pipeline completion.
- PR 08: scope `/fixit` by its exact commanded thread ID, not a thread-count limit. Preserve
  operator-selected suggestion and guarded-commit output. Move automatic deterministic fixes
  into resolve too, preserving eligible automatic commits without an author command.
- PR 09: include the publication redesign in this stack, but complete the spike and obtain
  separate approval before implementing it. Normal reviews complete even when verification
  is disabled; unverified findings wait for human approval. Confirmed and deterministic findings
  may publish automatically if all other publication gates pass.
- PR 10: add reuse telemetry only. Checkout-pool removal is outside this stack and needs a
  separately reviewed follow-up backed by measurements.
- PR 11: audit configuration without removing settings. Keep the mandatory 95% coverage
  thresholds and the README split; lowering coverage is outside this plan.

Resume point: hand this confirmed plan to the implementation workflow only when explicitly
resumed. Preserve the PR 04 compatibility prerequisite and PR 09 spike-approval checkpoint.

> Diffs are review diffs taken from the snapshot. Hunk line numbers are approximate, so apply them
> by hand (or hand a PR section to a coding agent) rather than with `git apply`.

## Correction to the first analysis

Not every "legacy" branch is dead. `ReviewRun.FindingObservations == null` is still produced by
current code (the worker's failure journal, the draft run shell, the reaper). Those null-handling
branches **stay**. Only the profiling-specific legacy paths are unreachable, and PR 03 removes them.
So there is no separate "remove legacy branches" PR.

## Stack overview

| # | Branch | Title (Conventional Commit) | Risk | Net LOC (≈) |
|---|---|---|---|---|
| 01 | `cleanup/01-docs` | `docs: fix stale facts and remove finished execution plans` | none | −610 |
| 02 | `cleanup/02-config-shims` | `chore: drop one-release config warnings and audit ticket ids` | none | −20 |
| 03 | `cleanup/03-profiling` | `refactor: remove retired model-profiling subsystem` | low | −1,900 |
| 04 | `cleanup/04-upstream-responses` | `refactor(infra): use Microsoft.Extensions.AI.OpenAI Responses client` | medium | −3,300 |
| 05 | `cleanup/05-sqlite-queue` | `refactor(service): make the SQLite queue the only queue` | low–medium | −120 |
| 06 | `cleanup/06-claims` | `refactor(service): TTL-free in-process PR claims` | medium | −150 |
| 07 | `cleanup/07-fixers` | `refactor(autofix): keep only the homoglyph deterministic fixer` | low | −1,400 |
| 08 | `cleanup/08-fixit-via-resolve` | `refactor: route commanded and automatic fixes through resolve` | high | re-estimate after migration design |
| 09 | `cleanup/09-single-publisher` | `refactor: one publication path (draft + auto-approve)` | high | spike approval, then implementation |
| 10 | `cleanup/10-checkouts` | `perf(workspaces): measure pooled checkout reuse` | low | telemetry only |
| 11 | `cleanup/11-gates-config` | `docs: audit configuration and split the README` | low | no settings removed |

Dependencies: 05 → 06, 07 → 08 → 09. Everything else is order-independent but stacked for
a linear history.

## Stacking workflow

```bash
git switch main && git pull
git switch -c cleanup/01-docs            # work, commit
git switch -c cleanup/02-config-shims    # branches from 01
# ...
gh pr create --base main --head cleanup/01-docs
gh pr create --base cleanup/01-docs --head cleanup/02-config-shims
# After review changes lower in the stack, restack everything in one go:
git switch cleanup/11-gates-config && git rebase --update-refs main
git push --force-with-lease --all   # only the cleanup/* branches
```

Merge bottom-up. After 01 merges, GitHub retargets 02 to `main` automatically if
"delete branch on merge" is enabled.

Per-PR check (every PR):

```bash
dotnet build --no-restore -warnaserror
dotnet test -p:CollectCoverage=true
git grep -n "<removed symbol>"   # must return nothing
```

---

## PR 01 — `docs: fix stale facts and remove finished execution plans`

**Delete** (finished task logs; this plan replaces `cleanup-follow-ups.md`):

- `docs/dashboard-refactoring-plan.md` (366 lines)
- `docs/dashboard-refactoring-progress.md` (65, contains a local `D:/pvt/...` path)
- `docs/dashboard-costs-and-shortcuts.md` (125)
- `docs/cleanup-follow-ups.md` (56)

Keep `review-prompt-audit.md` and `review-policy-evaluation.md`: the README links to them as rationale.

**Fix stale facts.** Stage numbers shift whenever verification or commit-fixes is toggled, so the
fix refers to stages by name.

```diff
--- a/README.md
+++ b/README.md
@@ -12,4 +12,5 @@
     Domain/                   models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
     Analysis/                 DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
-                              homoglyph analyzer, LineEditEngine, PathSafety
+                              homoglyph analyzer, PathSafety
+    Shared/Editing/           LineEditEngine, HashLineEditor (hash-anchored edits for fix passes)
     Reasoning/                NativeReviewAgent, RepoReadTools, prompt preparation, RuleBook
@@ -26,2 +27,2 @@
   ReviewForge.Service/        ASP.NET host: Endpoints, Queue/ (ReviewQueue+RunTracker, InFlightClaims),
-                              Security/ (API-key filter), Logging/ (per-run JSONL), hosted workers
+                              Security/ (API keys, dashboard sessions), Dashboard/ + Components/ (Blazor UI), hosted workers
@@ -357,3 +358,3 @@
 - `Host:StaleShellMinutes` — 10 by default. At startup, in-flight run shells
-  (persisted by begin-run, never finalized — a crash between stages 9 and 13) older than
+  (persisted by begin-run, never finalized — a crash between begin-run and persist-run) older than
   this are reaped and finalized as failures so a crashed head can be re-reviewed after a
@@ -663,3 +664,6 @@
   `.git`, `.env*`, `*.pem`, `*.key`, `secrets`. No shell tool exists.
-- ADO writes happen only in stages 8–10. PAT is never logged.
+- Azure DevOps writes happen only in `commit-fixes` (push), `triage-threads` and
+  `publish-findings` (review pipeline), `resolve-commit-push` and `reply-comments` (resolve
+  pipeline), and outside pipelines in explicit draft publication and pushed-fix recovery.
+  The PAT is never logged.
 - Codex auth file is rewritten atomically (temp + move) on token rotation.
```

The MCP tool list in AGENTS.md is incomplete (`enqueue_review_draft`, `get_review_findings`,
`publish_review_findings` and `enqueue_resolution` are missing), the HashLineEditor path is wrong, and the
config section list names sections that don't exist:

```diff
--- a/AGENTS.md
+++ b/AGENTS.md
@@ -18,3 +18,4 @@
     Domain/                    models, ReviewGate, RunClassifier, ThreadTriage, FailureBackoff
     Analysis/                  DedupeKey (shift-proof), DiffIndex, AnchorResolver, DiffBlockSplit,
-                               homoglyph analyzer, LineEditEngine, PathSafety
+                               homoglyph analyzer, PathSafety
+    Shared/Editing/            LineEditEngine, HashLineEditor
@@ -62,3 +63,3 @@
    can be swapped for a port if Core is ever hosted out-of-process.
-   `Reasoning/HashLineEditor.cs` (author-commanded fix passes)
+   `Shared/Editing/HashLineEditor.cs` (author-commanded fix passes and resolve edits)
    is under the same direct-IO exception; see rule 6 for the writable-set discipline. All
@@ -129,4 +130,4 @@
 - Options are typed records/classes with DataAnnotations, validated fail-fast at startup.
-  Config sections: `Ado`, `Reasoning`, `Review`, `Workspace`, `Persistence`, `Git`, `Host`, `Api`,
-  `ApiDocs`, `AutoFix`, `Resolve`, `VerifyFindings`, `Enrichment`, `Discovery`, `RepoReadTools`.
+  Config sections: `Ado`, `Api`, `ApiDocs`, `AutoFix`, `Discovery`, `Git`, `Host`, `Persistence`,
+  `Reasoning`, `Resolve`, `Review` (incl. `Review:Enrichment`), `VerifyFindings`, `Workspace`.
   Environment overrides use double underscore, e.g. `Review__MaxIterations=50`.
@@ -155,3 +156,5 @@
 `POST /mcp` (MCP server, Streamable HTTP via ModelContextProtocol.AspNetCore) exposing
-`enqueue_review` / `get_review_status` / `list_open_prs` for agent-chat clients; submission
+`enqueue_review` / `enqueue_review_draft` / `get_review_findings` / `publish_review_findings` /
+`enqueue_resolution` / `get_review_status` / `list_open_prs` for agent-chat clients; submission
 and status delegate to `Api/RunSubmissionService.cs`, the single path shared with the REST
```

Add `enqueue_resolution` to the README's MCP paragraph as well.

One link points at a deleted file. Keep its still-open browser-verification gap by moving the progress doc's
"Open verification / risks" bullets into `docs/dashboard.md` before deleting it:

```diff
--- a/src/ReviewForge.Service/Dashboard/README.md
+++ b/src/ReviewForge.Service/Dashboard/README.md
-See the [dashboard guide](../../../docs/dashboard.md) and [implementation ledger](../../../docs/dashboard-refactoring-progress.md).
+See the [dashboard guide](../../../docs/dashboard.md), including its open browser-verification items.
```

**Also:** two `aspire.config.json` files have diverged (root: `language` + relative project path;
AppHost: `sdk.version`). Keep the one `aspire run` actually reads from the repo root and delete the other.

---

## PR 02 — `chore: drop one-release config warnings and audit ticket ids`

The TOML migration was already a breaking change, so the one-release warnings have done their job.

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
@@ -64,16 +64,6 @@
         services.AddOptions<ReviewOptions>()
             .Bind(configuration.GetSection(ReviewOptions.SectionName))
-            .PostConfigure<ILoggerFactory>((_, loggerFactory) =>
-            {
-                var logger = loggerFactory.CreateLogger<ReviewOptions>();
-                if (configuration["RepoReadTools:GrepMaxMs"] is not null
-                    || configuration["RepoReadTools:GrepMaxLines"] is not null)
-                    logger.LogWarning(
-                        "Legacy RepoReadTools grep settings are ignored; configure Review:GrepMaxMs and Review:GrepMaxLines.");
-                if (configuration.GetSection("Review:Sharding").Exists())
-                    logger.LogWarning(
-                        "Review:Sharding configuration is obsolete and ignored; large diffs use Review:MaxDiffChars truncation.");
-            })
             .ValidateDataAnnotations()
```

```diff
--- a/README.md
+++ b/README.md
-- `Review:Sharding` was removed (unused); large diffs use the `MaxDiffChars` truncation path.
@@
   line (default 200k) budgets for one agent Grep call; the call aborts with a truncation
   marker when either is hit.
-  Legacy `RepoReadTools:GrepMaxMs` / `GrepMaxLines` keys are ignored and trigger a
-  one-release startup warning; migrate them to the `Review` keys.
@@
-- `Review:Enrichment:SymbolUsageEnabled` — enables symbol-usage context enrichment
-  (default false); move the former `Enrichment:SymbolUsageEnabled` key here.
-  `VerifyFindings` remains a separate option.
-- Legacy `Review:Sharding` keys are ignored and trigger a one-release startup warning.
+- `Review:Enrichment:SymbolUsageEnabled` — enables symbol-usage context enrichment
+  (default false).
```

Tests: delete the warning assertions in `tests/ReviewForge.Service.Tests/OptionsValidationTests.cs`
(`git grep -n "Sharding\|RepoReadTools:Grep" tests`).

**Audit ticket ids.** There are 34 comment references such as `(P1-11)`, `(P2-28)` and `OBS-2` that point at
an audit nobody can look up any more. Remove the tag and keep the sentence:

```diff
--- a/src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs
+++ b/src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs
-    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call (P2-28).</summary>
+    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call.</summary>
     public int GrepMaxMs { get; init; } = RepoReadTools.DefaultGrepMaxMs;
 
-    /// <summary>Aggregate line budget for one Grep tool call (P2-28).</summary>
+    /// <summary>Aggregate line budget for one Grep tool call.</summary>
```

```bash
git grep -nE "\((P[0-9]-[0-9]+|OBS-[0-9]+)\)|P[0-9]-[0-9]+:" -- src   # fix each hit; README "(OBS-2)" too
```

---

## PR 03 — `refactor: remove retired model-profiling subsystem`

**Why.** New runs never write profiles, and the next deployment requires a fresh database. So
`ModelProfiles`, `ModelCalls` and `ExecutionActivities` are always empty, and everything that reads,
expires or serves them is dead.

**Delete (src):**

- `src/ReviewForge.Core/Profiling/ModelProfile.cs`
- `src/ReviewForge.Core/Ports/IModelProfileStore.cs`
- `src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.Profiling.cs` (move its `ProfileCommand` helper first, see below)
- `src/ReviewForge.Service/Hosting/ModelProfileCleanupService.cs`
- `src/ReviewForge.Service/Hosting/ModelProfilingOptions.cs`
- `docs/model-profiling.md`

**Delete (tests):**

- `tests/ReviewForge.Core.Tests/ModelProfilingTests.cs`
- `tests/ReviewForge.Service.Tests/ModelProfilingLifecycleTests.cs`
- `tests/ReviewForge.Service.Tests/ModelProfileEndpointTests.cs`
- `tests/ReviewForge.Infrastructure.Tests/ModelProfileStoreTests.cs`
- `tests/ReviewForge.Testing/FakeFindingStore.Profiling.cs`
- `tests/ReviewForge.Testing/LegacyModelProfileCollector.cs`
- `tests/ReviewForge.Testing/LegacyExecutionActivityCollector.cs`

**Port, don't delete:** `tests/ReviewForge.Service.Tests/FinalizedProfileReclaimTests.cs` covers
"crash after finalization, before queue ack, must not execute again". That guarantee still holds via
`RunExecutions`. Rename it to `FinalizedExecutionReclaimTests` and seed with
`FinalizeExecutionAsync` instead of `FinalizeModelProfileAsync`. Do the same in
`RunExecutionStoreTests`, `ReviewWorkerTests` (drop `ThrowOnModelProfile*` and the
`"legacy-unavailable"` assertion) and `ExecutionReclaimTests` (`ThrowOnModelProfileRead` →
`ThrowOnExecutionRead`).

```diff
--- a/src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.Execution.cs
+++ b/src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.Execution.cs
@@ -1,3 +1,4 @@
+using System.Data.Common;
 using Microsoft.EntityFrameworkCore;
 using ReviewForge.Core.Ports;
 
@@ -5,14 +6,30 @@
 public sealed partial class SqliteFindingStore : IRunExecutionStore
 {
+    private static DbCommand RawCommand(DbConnection connection, DbTransaction? transaction, string sql,
+        params (string Name, object? Value)[] parameters)
+    {
+        var command = connection.CreateCommand();
+        command.Transaction = transaction;
+        command.CommandText = sql;
+        foreach (var (name, value) in parameters)
+        {
+            var parameter = command.CreateParameter();
+            parameter.ParameterName = name;
+            parameter.Value = value ?? DBNull.Value;
+            command.Parameters.Add(parameter);
+        }
+        return command;
+    }
+
     public async Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
     {
         await using var db = CreateContext();
         await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
-        // Legacy finalized profiles also represent committed execution completion. Expired or
-        // empty payloads do not change that fact. The worker separately validates the run row.
-        await using var command = ProfileCommand(db.Database.GetDbConnection(), null, """
+        // The worker separately validates the run row.
+        await using var command = RawCommand(db.Database.GetDbConnection(), null, """
             SELECT EXISTS(SELECT 1 FROM RunExecutions WHERE RunId=$run)
-                OR EXISTS(SELECT 1 FROM ModelProfiles WHERE RunId=$run AND Finalized=1)
             """, ("$run", runId.ToString("D")));
         return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0;
     }
@@
-        await using var command = ProfileCommand(db.Database.GetDbConnection(), null, """
+        await using var command = RawCommand(db.Database.GetDbConnection(), null, """
             INSERT OR IGNORE INTO RunExecutions (RunId,CompletedTicks) VALUES ($run,$completed)
```

```diff
--- a/tests/ReviewForge.Testing/FakeFindingStore.Execution.cs
+++ b/tests/ReviewForge.Testing/FakeFindingStore.Execution.cs
-    public async Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
+    public Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
     {
         BeforeExecutionRead?.Invoke(ct);
         ct.ThrowIfCancellationRequested();
         if (ThrowOnExecutionRead) throw new InvalidOperationException("execution read failed");
         lock (_FinalizedExecutions)
-            if (_FinalizedExecutions.Contains(runId)) return true;
-        // Deliberately retain legacy read failure knobs for legacy recovery tests.
-        return (await ReadModelProfileAsync(runId, 0, 1, DateTimeOffset.UtcNow, ct)).Finalized;
+            return Task.FromResult(_FinalizedExecutions.Contains(runId));
     }
```

```diff
--- a/src/ReviewForge.Service/Api/Endpoints.cs
+++ b/src/ReviewForge.Service/Api/Endpoints.cs
@@ -84,7 +84,0 @@
-        reviews.MapGet("/{runId:guid}/model-calls", GetModelCalls)
-            .WithMetadata(new DashboardSessionAccess())
-            .RequireRateLimiting(ApiKeyOptions.StatusPolicy)
-            .Produces<ModelProfilePage>()
-            .Produces<TechnicianErrorResponse>(400)
-            .Produces<TechnicianErrorResponse>(404);
-
         reviews.MapGet("/{runId:guid}/details", GetRunDetails)
@@ -176,21 +169,0 @@
-    private static async Task<IResult> GetModelCalls(Guid runId, RunSubmissionService runs,
-        IModelProfileStore profiles, TimeProvider clock, CancellationToken ct,
-        long after = 0, int count = 50)
-    {
-        if (after < 0 || count is < 1 or > 100)
-            return TypedResults.BadRequest(new TechnicianErrorResponse("invalid-profile-page"));
-        var status = await runs.GetStatusAsync(runId, ct).ConfigureAwait(false);
-        if (status is null) return TypedResults.NotFound(new TechnicianErrorResponse("run-not-found"));
-        if (status.State is RunState.Queued or RunState.Running or RunState.Skipped)
-            return TypedResults.Ok(new ModelProfilePage(
-                status.State == RunState.Skipped ? "skipped-not-recorded" : "not-yet-available",
-                runId, null, 0, false, false, [], null));
-        // Historical metadata profiles remain readable, including expired and incomplete ones.
-        // Executions made before/after profiler retirement without a stored profile report the
-        // established empty profiling-unavailable shape; never fabricate a zero-call success.
-        var page = await profiles.ReadModelProfileAsync(runId, after, count, clock.GetUtcNow(), ct).ConfigureAwait(false);
-        return page.State == ModelProfilePage.LegacyUnavailable
-            ? TypedResults.Ok(new ModelProfilePage(ModelProfilePage.ProfilingUnavailable, runId, null, 0, false, false, [], null))
-            : TypedResults.Ok(page);
-    }
-
```

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Adapters.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Adapters.cs
         services.AddSingleton<IRunExecutionStore>(sp =>
             sp.GetRequiredService<IFindingStore>() as IRunExecutionStore
             ?? throw new InvalidOperationException("The registered finding store must support execution completion."));
-        services.AddSingleton<IModelProfileStore>(sp =>
-            sp.GetRequiredService<IFindingStore>() as IModelProfileStore
-            ?? throw new InvalidOperationException("The registered finding store must support model profiling."));
         services.AddSingleton<IRunHistoryStore>(sp =>
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
         services.AddHostedService<ShellReaperService>();
-        services.AddHostedService<ModelProfileCleanupService>();
         return services;
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
-        AddValidatedOptions<ModelProfilingOptions>(services, configuration, ModelProfilingOptions.SectionName);
         AddValidatedOptions<WorkspaceOptions>(services, configuration, WorkspaceOptions.SectionName);
```

```diff
--- a/tests/ReviewForge.Architecture.Tests/ArchitectureTests.cs
+++ b/tests/ReviewForge.Architecture.Tests/ArchitectureTests.cs
-using ReviewForge.Core.Profiling;
@@ -79,12 +78,0 @@
-    [Fact]
-    public void Model_profiling_contracts_have_no_vendor_or_persistence_dependencies()
-    {
-        AssertRule(Types.InAssembly(Core).That().ResideInNamespaceStartingWith("ReviewForge.Core.Profiling")
-            .ShouldNot().HaveDependencyOnAny("ReviewForge.Infrastructure", "Microsoft.EntityFrameworkCore",
-                "Microsoft.Data.Sqlite", "OpenAI", "System.Net.Http", "System.IO").GetResult());
-        Assert.All(Enum.GetNames<StageId>(), stage =>
-            Assert.Equal(stage, ModelProfileCollector.SafeStage(stage)));
-        Assert.True(typeof(IModelProfileStore).IsAssignableFrom(typeof(SqliteFindingStore)));
-        Assert.True(typeof(IModelProfileStore).IsAssignableFrom(typeof(FakeFindingStore)));
-    }
-
@@ -96,2 +84,0 @@ Execution_storage_uses_ports_and_retires_provider_recording_decorators
-        Assert.Equal(typeof(FakeFindingStore).Assembly,
-            typeof(ModelProfileCollector).Assembly);
@@ -152 +138 @@
-            "RunHistoryItem", "RunHistoryPage", "ModelProfilePage",
+            "RunHistoryItem", "RunHistoryPage",
```

**Schema.** Don't edit the applied initial migration. Add a new one:

```bash
SERVICE_ROOT="$(pwd)/src/ReviewForge.Service"
dotnet ef migrations add DropModelProfiling \
  --project src/ReviewForge.Infrastructure --startup-project src/ReviewForge.Service \
  --output-dir Persistence/Migrations -- --contentRoot "$SERVICE_ROOT" --environment Production
```

```diff
--- a/src/ReviewForge.Infrastructure/Persistence/Migrations/<timestamp>_DropModelProfiling.cs
+++ b/src/ReviewForge.Infrastructure/Persistence/Migrations/<timestamp>_DropModelProfiling.cs
     protected override void Up(MigrationBuilder migrationBuilder)
     {
+        migrationBuilder.Sql("""
+            DROP INDEX IF EXISTS IX_ModelProfiles_Expiry;
+            DROP TABLE IF EXISTS ExecutionActivities;
+            DROP TABLE IF EXISTS ModelCalls;
+            DROP TABLE IF EXISTS ModelProfiles;
+            """);
     }
 
     protected override void Down(MigrationBuilder migrationBuilder)
     {
+        // Recreate empty tables only; dropped profile data is not restored.
+        migrationBuilder.Sql("""
+            CREATE TABLE ModelProfiles (
+                RunId TEXT NOT NULL PRIMARY KEY, ProfileId TEXT NOT NULL,
+                ObservedCalls INTEGER NOT NULL, Truncated INTEGER NOT NULL,
+                Incomplete INTEGER NOT NULL, Finalized INTEGER NOT NULL,
+                CompletedTicks INTEGER NULL, ExpiresTicks INTEGER NULL, Expired INTEGER NOT NULL DEFAULT 0,
+                SchemaVersion INTEGER NOT NULL, SummaryJson TEXT NULL);
+            CREATE TABLE ModelCalls (
+                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, CallId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
+                PRIMARY KEY (RunId, Sequence), UNIQUE (CallId));
+            CREATE TABLE ExecutionActivities (
+                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, ActivityId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
+                PRIMARY KEY (RunId, Sequence), UNIQUE (ActivityId));
+            CREATE INDEX IX_ModelProfiles_Expiry ON ModelProfiles (Expired, ExpiresTicks);
+            """);
     }
```

If the fresh-database deployment has **not** happened yet, the alternative is to remove the three
tables from `InitialSqliteSchema.sql` and skip the new migration. Do that only if no database anywhere has
applied `20261205202635_InitialSqliteSchema`.

**Docs:**

- AGENTS.md rule 9: drop "See `docs/model-profiling.md` for historical metadata profiles."
- `docs/dashboard.md`: remove the `/model-calls` row (≈ line 159) and the paragraph at ≈ 520.
- `src/ReviewForge.Service/Dashboard/README.md:134`: remove the legacy profiling link.
- Dashboard UI wording: `"Unknown / legacy"` → `"Unknown"` in `RunFindingCard.razor`, and "legacy or not
  yet captured" → "not captured" in `RunDetail.razor` and `RunContextView.razor`. The null states stay.

**Verify:** `git grep -n "ModelProfil\|ModelCall\|ExecutionActivit\|model-calls"` returns only the
new migration.

---

## PR 04 — `refactor(infra): use Microsoft.Extensions.AI.OpenAI Responses client`

**Why.** `Infrastructure/Chat` carries a copy of Microsoft's Responses `IChatClient` adapter (it still has the
.NET Foundation header), about 2.85k lines including reflection into non-public `ResponsesClient`
overloads. `ChatClientFactory` only uses standard knobs (custom `Transport`, `RetryPolicy`,
`RawRepresentationFactory`), all of which the upstream adapter supports. The upstream package exposes
`ResponsesClient.AsIChatClient(...)` in the `Microsoft.Extensions.AI` namespace.

**Delete:**

- `Chat/ResponsesChatClientAdapter.cs`, `Chat/ResponsesRequestMapper.cs`, `Chat/ResponsesResponseMapper.cs`,
  `Chat/ResponsesStreamingMapper.cs`, `Chat/ResponsesClientContinuationToken.cs`
- `Chat/OpenAIClientExtensions.cs`, `Chat/OpenAIJsonContext.cs`, `Chat/OpenAIRequestPolicies.cs`,
  `Chat/RequestOptionsExtensions.cs`
- Tests: `OpenAIAdapterHelperTests.cs`, `OpenAIJsonContextCoverageTests.cs`, `ResponsesToolMappingTests.cs`
  (move any test that exercises *our* factory behaviour through a stub handler into `ChatClientFactoryTests`)

This also resolves the three unused members from the old `cleanup-follow-ups.md` (`PatchModelIfNotSet`,
`OpenAIApiTypeChatCompletions`, `ToResponseTokenUsage`).

```diff
--- a/Directory.Packages.props
+++ b/Directory.Packages.props
     <PackageVersion Include="Microsoft.Extensions.AI" Version="11.0.1" />
+    <PackageVersion Include="Microsoft.Extensions.AI.OpenAI" Version="<same band as M.E.AI 11.0.1, compatible with OpenAI 2.15.0>" />
--- a/src/ReviewForge.Infrastructure/ReviewForge.Infrastructure.csproj
+++ b/src/ReviewForge.Infrastructure/ReviewForge.Infrastructure.csproj
         <PackageReference Include="Microsoft.Extensions.AI"/>
+        <PackageReference Include="Microsoft.Extensions.AI.OpenAI"/>
```

```diff
--- a/src/ReviewForge.Infrastructure/Chat/ChatClientFactory.cs
+++ b/src/ReviewForge.Infrastructure/Chat/ChatClientFactory.cs
@@ private IChatClient CreateCodexClient()
         var authHttp = new HttpClient(transportHandler);
 
-        var client = new ResponsesChatClientAdapter(
-            new OpenAIClient(new ApiKeyCredential("unused"), new OpenAIClientOptions
-            {
-                Endpoint = new Uri(CodexEndpoint),
-                RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
-                Transport = new HttpClientPipelineTransport(authHttp),
-            }).GetResponsesClient());
+        var client = new OpenAIClient(new ApiKeyCredential("unused"), new OpenAIClientOptions
+            {
+                Endpoint = new Uri(CodexEndpoint),
+                RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
+                Transport = new HttpClientPipelineTransport(authHttp),
+            })
+            .GetResponsesClient()
+            .AsIChatClient();
@@ private IChatClient CreateOpenAiClient()
-        return new ChatClientBuilder(new ResponsesChatClientAdapter(
-            new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions).GetResponsesClient()))
+        return new ChatClientBuilder(
+                new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions).GetResponsesClient().AsIChatClient())
             .ConfigureOptions(options => ConfigureLocalHistory(options, streaming: false))
             .Build();
```

**Must keep working** (add or keep tests through `ChatClientFactory` with `StubHttpMessageHandler`):

1. The `store=false` and `stream=true` (Codex) request bodies produced via `RawRepresentationFactory`.
2. Function-call round-trips with local history (no `previous_response_id`).
3. Usage mapping, including the upstream representation of cached-input and reasoning token
   counts. `TokenUsageDiagnostic.From` currently reads only input, output and total counts;
   stage diagnostics and the dashboard do not currently consume those specialized counts.
4. `CodexStreamingChatClient` turning non-streaming calls into one SSE stream.
5. No SDK retries: `ClientRetryPolicy(0)` is still applied.
6. Stateless encrypted-reasoning replay across tool turns: preserve protected reasoning data
   and required reasoning item IDs with `store=false`, without `previous_response_id`. Cover
   streaming Codex and non-streaming OpenAI factory paths with stubbed HTTP responses.

**Readiness:** select and verify an exact compatible package version before deleting the vendored
adapter; the placeholder above is not a resolved dependency. Upstream documentation retrieved
for review was not version-specific evidence for 11.0.1.

**Risks:** specialized usage fields or keys may differ upstream. Check their actual consumers
before adapting anything; do not extend diagnostics or pricing merely to justify this replacement.
Infrastructure coverage can drop when well-covered adapter code is removed. Add meaningful tests
for remaining production behavior as needed; do not lower the mandatory 95% gate or retain dead
code solely to preserve the percentage.

**Fallback** if a hard blocker shows up: keep the vendored adapter and delete only the three unused
members and their dedicated tests (`PatchModelIfNotSet_*` in `OpenAIAdapterHelperTests`,
`Response_usage_mapping_preserves_cache_and_reasoning_subcounts`).

---

## PR 05 — `refactor(service): make the SQLite queue the only queue`

**Why.** SQLite is always present (store, migrations), and the durable queue is implemented and tested.
Two modes mean two status read-through paths and a default (`Memory`) that loses queued runs
on restart.

**Behaviour change:** queued runs now survive restarts by default (re-claimed after the 10-minute lease).

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Adapters.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Adapters.cs
-        services.AddSingleton<ReviewQueue>();
         services.AddSingleton<IReviewQueue>(sp =>
         {
             var opts = sp.GetRequiredService<IOptions<PersistenceOptions>>().Value;
-            return opts.QueueMode switch
-            {
-                QueueMode.Sqlite => new SqliteReviewQueue(opts.StoreConnectionString,
-                    journalMode: ParseDefinedEnum<StoreJournalMode>(opts.JournalMode, "Persistence:JournalMode")),
-                QueueMode.Memory => sp.GetRequiredService<ReviewQueue>(),
-                _ => throw new InvalidOperationException("Unsupported Persistence:QueueMode."),
-            };
+            return new SqliteReviewQueue(opts.StoreConnectionString,
+                journalMode: ParseDefinedEnum<StoreJournalMode>(opts.JournalMode, "Persistence:JournalMode"));
         });
```

```diff
--- a/src/ReviewForge.Service/Configuration/PersistenceOptions.cs
+++ b/src/ReviewForge.Service/Configuration/PersistenceOptions.cs
-    /// <summary>SQLite connection string for the finding store and optional durable queue.</summary>
+    /// <summary>SQLite connection string for the finding store and the durable queue.</summary>
     public string StoreConnectionString { get; init; } = "Data Source=reviewforge.db";
 
-    /// <summary>Ingest queue backing: Memory (default) or Sqlite (durable rows on the store's database file).</summary>
-    public QueueMode QueueMode { get; init; } = QueueMode.Memory;
-
     /// <summary>Wal (default) | Delete. WAL requires POSIX advisory locks; use Delete on network filesystems.</summary>
```

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Options.cs
-        var persistenceConfiguration = NormalizeEnumConfiguration<QueueMode>(
-            configuration, PersistenceOptions.SectionName, nameof(PersistenceOptions.QueueMode));
         services.AddOptions<PersistenceOptions>()
-            .Bind(persistenceConfiguration.GetSection(PersistenceOptions.SectionName))
+            .Bind(configuration.GetSection(PersistenceOptions.SectionName))
             .ValidateDataAnnotations()
             .Validate(o => Enum.TryParse<StoreJournalMode>(o.JournalMode, true, out var jm) && Enum.IsDefined(jm),
                 "Persistence:JournalMode must be Wal | Delete")
-            .Validate(o => Enum.IsDefined(o.QueueMode),
-                "Persistence:QueueMode must be Memory | Sqlite")
             .Validate(o => o.Retention.Days >= 1, "Persistence:Retention:Days must be at least 1")
--- a/src/ReviewForge.Service/config.toml
+++ b/src/ReviewForge.Service/config.toml
 [Persistence]
 StoreConnectionString = "Data Source=./work/reviewforge.db"
-QueueMode = "Memory"
 JournalMode = "Wal"
```

**Move, don't delete, the in-memory queue.** About 15 Service test files construct `new ReviewQueue(...)`
as a convenient double. The class depends only on Core types, so it can live in the shared test layer:

- Move the `ReviewQueue` class out of `src/ReviewForge.Service/Queue/ReviewQueue.cs` to
  `tests/ReviewForge.Testing/InMemoryReviewQueue.cs` (namespace `ReviewForge.Testing`, rename the type).
  Keep `RunStatus`, `RunState` and `RunTracker` in Service, and delete the `QueueMode` enum.
- `WebApplicationFactory`-based tests: swap `IReviewQueue` for `InMemoryReviewQueue` in DI where
  they relied on the Memory default.
- Update `QueueTests.cs` to target `InMemoryReviewQueue` (fake contract) and keep
  the SQLite queue tests as the production contract.

Docs: README `Persistence:QueueMode` bullet → "the ingest queue is durable SQLite rows on the store's
database file"; remove "with the default `Memory` mode in-flight status is lost on restart".

---

## PR 06 — `refactor(service): TTL-free in-process PR claims`

**Why.** `InFlightClaims` is an in-memory dictionary in a single process, yet it has a 2-hour TTL,
expiry telemetry, and a `ClaimHeartbeat` background timer started for *every* dashboard action
(decision save, batch decision, compare, publish, reconcile, pushed-fix recovery), even when those
take milliseconds. A restart already wipes all claims. TTLs only make sense across processes, and that
job belongs to the durable queue lease, which is the one thing that still needs renewing.

```csharp
// src/ReviewForge.Service/Queue/InFlightClaims.cs — full replacement
using System.Collections.Concurrent;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>Per-PR in-process reservation. Released by the owner in finally; a restart clears all.</summary>
public sealed class InFlightClaims
{
    private readonly ConcurrentDictionary<PrKey, Guid> _Claims = new();

    public int ActiveCount => _Claims.Count;

    public bool TryClaim(PrKey pr, Guid owner, out Guid? holder)
    {
        if (_Claims.TryAdd(pr, owner)) { holder = null; ClaimsTelemetry.ClaimAcquired.Add(1); return true; }
        holder = _Claims.TryGetValue(pr, out var h) ? h : null;
        ClaimsTelemetry.ClaimRejected.Add(1);
        return false;
    }

    public void Release(PrKey pr, Guid owner) => _Claims.TryRemove(KeyValuePair.Create(pr, owner));

    public bool IsHeldBy(PrKey pr, Guid owner) => _Claims.TryGetValue(pr, out var h) && h == owner;

    public bool IsClaimed(PrKey pr) => _Claims.ContainsKey(pr);

    public IReadOnlyDictionary<PrKey, Guid> Snapshot() => new Dictionary<PrKey, Guid>(_Claims);
}
```

Call sites: replace `claims.Renew(pr, id)` with `claims.IsHeldBy(pr, id)` (same meaning without a TTL)
and remove the heartbeat scaffolding. Example (repeat in `DraftReviewService` ×3,
`FindingDecisionService`, `FindingDecisionService.Batch`, `PushedFixRecoveryService`):

```diff
--- a/src/ReviewForge.Service/Api/DraftReviewService.cs
+++ b/src/ReviewForge.Service/Api/DraftReviewService.cs
         if (!claims.TryClaim(pr, claimId, out _)) return new(false, "busy");
-        using var heartbeatStop = new CancellationTokenSource();
-        var heartbeat = new ClaimHeartbeat(claims, pr, claimId, claims.Ttl / 3).RunUntilCancelled(heartbeatStop.Token);
         try
         {
@@
-            if (!claims.Renew(pr, claimId)) return new(false, "busy");
+            if (!claims.IsHeldBy(pr, claimId)) return new(false, "busy");
@@
         finally
         {
-            await heartbeatStop.CancelAsync().ConfigureAwait(false);
-            await heartbeat.ConfigureAwait(false);
             claims.Release(pr, claimId);
         }
```

The worker keeps a heartbeat, but only for the durable lease. If renewal returns false OR
throws, publication must stop and execution must be cancelled promptly. The following worker
diff illustrates guard wiring only; implementation must also supervise the heartbeat concurrently
with the pipeline, as required below. Awaiting it only after pipeline completion is insufficient:

```diff
--- a/src/ReviewForge.Service/Reviews/ReviewWorker.cs
+++ b/src/ReviewForge.Service/Reviews/ReviewWorker.cs
+                var lease = new QueueLeaseHeartbeat(queue, request.RunId, TimeSpan.FromMinutes(3), _Clock);
                 ctx = new ReviewContext(request.Pr, _Clock.GetUtcNow(), request.RunId)
                 {
                     RunKind = request.Kind,
-                    PublishGuard = () => claims.IsHeldBy(request.Pr, request.RunId),
+                    PublishGuard = () => claims.IsHeldBy(request.Pr, request.RunId) && !lease.Lost,
@@
-                // Keep the reservation alive for the whole run so a review that outlives the
-                // claim TTL does not admit a duplicate; the publish guard still fails the run
-                // safely if the claim is ever lost. The durable queue's claim lease (default
-                // 10 min) renews on the same tick, so the interval is capped well under it —
-                // the in-memory TTL alone would allow a 30-minute cadence.
+                // The PR claim lives until finally. Only the durable queue lease (10 min TTL)
+                // needs renewing so no other worker reclaims a live run.
                 using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
-                var heartbeatInterval = TimeSpan.FromTicks(Math.Max(claims.Ttl.Ticks / 4, TimeSpan.FromSeconds(1).Ticks));
-                if (heartbeatInterval > TimeSpan.FromMinutes(3))
-                {
-                    heartbeatInterval = TimeSpan.FromMinutes(3);
-                }
-
-                var heartbeat = new ClaimHeartbeat(
-                        claims, request.Pr, request.RunId, heartbeatInterval,
-                        time: _Clock,
-                        renewDurableClaim: () => queue.RenewClaim(request.RunId))
-                    .RunUntilCancelled(heartbeatCts.Token);
+                var heartbeat = lease.RunUntilCancelled(heartbeatCts.Token);
```

Replace `ClaimHeartbeat.cs` with `QueueLeaseHeartbeat.cs` only after defining and testing
this lifecycle contract:

- A false `RenewClaim` result marks the lease lost before signalling execution cancellation.
- A renewal exception also marks the lease lost before signalling cancellation; preserve and
  surface that exception as a run failure, not a successful heartbeat completion.
- Run the pipeline with a run-scoped cancellation token linked to host shutdown. Supervise
  heartbeat failure while the pipeline is running, not only in its cleanup. Lease loss is a
  failure, not an ordinary host-shutdown cancellation or gate skip.
- `PublishGuard` checks both the PR claim and the fail-closed lease state. Once lost, the lease
  cannot become valid again for that execution.
- Stop and await the heartbeat during bounded cleanup and preserve existing failure persistence,
  execution-finalization and queue-acknowledgement semantics. Host-requested cancellation alone
  is not a renewal failure.

Regression tests must cover renewal returning false, renewal throwing during a blocked pipeline,
publication attempted after either failure, normal renewal and host cancellation. Prove that
execution receives cancellation promptly and that subsequent publication is rejected, without
waiting for the normal pipeline completion path.

`ReviewWorker`'s "claim lost while queued" branch stays. It still covers a restart while the request was
queued; only its comment changes. Remove `ClaimExpired`, `ClaimRenewed` and `ClaimRenewalFailed` from
`ClaimsTelemetry`, and delete the TTL/expiry tests in `InFlightClaims`/`ClaimHeartbeat` tests.

**Risk:** a run that hangs forever now holds its PR claim until it is cancelled. The old heartbeat
renewed it while the process lived, so in practice nothing changes. Make sure every `TryClaim` has a
matching `Release` in a `finally` (`git grep -n "TryClaim("`; there are 10 call sites).

---

## PR 07 — `refactor(autofix): keep only the homoglyph deterministic fixer`

**Why.** The bash, Python and Docker fixers are hand-written line parsers (764 src lines, about 400 test lines
in `AutoFixFixerTests` alone). They're off by default and outside your stack, and the LLM suggestion path
already covers those rules. The homoglyph fixer stays: its findings come from the deterministic
analyzer, not the model.

**Delete:** `src/ReviewForge.Core/AutoFix/Fixers/{BashUnquotedVarsFixer,BashSetEMissingFixer,PythonMutableDefaultArgFixer,DockerAddToCopyFixer}.cs`

```diff
--- a/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
+++ b/src/ReviewForge.Service/Hosting/ServiceCollectionExtensions.Pipeline.cs
         services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier"));
         services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/confusable-keyword"));
-        services.AddSingleton<IFindingFixer, BashUnquotedVarsFixer>();
-        services.AddSingleton<IFindingFixer, BashSetEMissingFixer>();
-        services.AddSingleton<IFindingFixer, PythonMutableDefaultArgFixer>();
-        services.AddSingleton<IFindingFixer, DockerAddToCopyFixer>();
         services.AddSingleton<IFindingFixer[]>(sp => sp.GetServices<IFindingFixer>().ToArray());
```

```diff
--- a/README.md
+++ b/README.md
 - **Deterministic** — a validated finding whose rule has a registered, enabled fixer
-  (v1: `homoglyph/mixed-script-identifier`, `homoglyph/confusable-keyword`,
-  `bash.unquoted-vars`, `bash.set-e-missing`, `py.mutable-default-arg`,
-  `docker.add-vs-copy`) gets a pure-C# proposal. Suggestion mode performs **zero checkout
+  (`homoglyph/mixed-script-identifier`, `homoglyph/confusable-keyword`) gets a pure-C#
+  proposal. Suggestion mode performs **zero checkout
   writes**; CommitOnHead materializes accepted fixes in a run-scoped private checkout.
```

Tests:

- `AutoFixFixerTests.cs`: delete the `Bash_*`, `SetE_*`, `Python_*` and `Docker_*` cases, and keep `Homoglyph_*`.
- `AutoFixStageTests.cs` and `AutoFixStageCommitTests.cs` each use one bash fixer as a vehicle. Replace it
  with a shared `StubFixer(ruleId)` in `ReviewForge.Testing`, promoted from the private copies in
  `FindingFixerRegistryTests` and `AutoFixFixerTests`.

Rule packs (`bash.json`, `python.json`, `dockerfile.json`) stay unchanged: the rules still drive LLM findings.
Operators who listed those rule ids in `AutoFix:AllowedRuleIds` get the existing startup warning
("has no registered fixer").

---

## PR 08 — `refactor: route commanded and automatic fixes through resolve`

**Why.** Two systems edit, commit and push on behalf of the PR author:

| Concern | `/fixit` (review pipeline) | `/resolve` (resolve pipeline) |
|---|---|---|
| Command detection | `FixCommandDetector` | `ResolveCommandDetector` |
| Edit pass | `AutoFixFindingsStage.RunCommandedPassAsync` | `ApplyFixesStage` |
| Commit + push guards | `CommitFixesStage` (claim → `GetRemoteTipAsync` → `PushAsync` CAS) | `ResolveCommitPushStage` (same sequence) |
| Durable outcome | `PushedFixes` table + `PushedFixPublisher` / `PushedFixRecovery` | `ResolveActions` table |
| Reply reconciliation | `PublishFindingsStage` + discovery recovery pass | `ReplyCommentsStage` |

**Confirmed target.** `/fixit` becomes a resolve command scoped to its exact commanded thread.
Automatic deterministic fixes move into resolve too; eligible automatic commits do not require
an author command. Preserve the existing author/rule gates, bounded writable sets, private
checkout discipline, verification, claim/head-pin/fast-forward push guards and durable outcomes.
This does not authorize edits to unrelated comments or files.

The review pipeline becomes read-only once both paths have migrated, apart from publishing
suggestions. Route eligible deterministic proposals to the shared resolve editing/publication
lifecycle without reclassifying them as human commands. Preserve command-only filtering for
ordinary `/resolve` requests; the automatic path must retain its own existing eligibility gates.
Keep the review commit and recovery paths operational until replacements pass parity tests.

**Thread-scope requirement:** carry the commanded thread ID through submission, collection and
planning, and restrict execution to that thread. A count limit is not authorization: the current
collector scans the PR and the planner orders candidates by file and thread ID. `MaxThreads=1`
alone could select another thread. Test a PR with several eligible threads, including one sorted
before the commanded thread; only the commanded thread's bounded writable set may be edited.
Discovery, command authorization, watermark and deferred-retry handling must preserve this scope.

**Confirmed output behavior:** preserve operator-selected Suggestion and Commit modes.
Add suggestion support to resolve: render the bounded proposed edit as an ADO suggestion,
revert temporary edits and do not run commit/push in Suggestion mode. Commit mode uses the
existing guarded commit/push lifecycle. Do not silently turn a suggestion deployment into a
commit deployment. Design the configuration transition so existing AutoFix output selections
retain their meaning; preserve ordinary `/resolve` output behavior as well.

Regression tests must cover both modes for `/fixit` and automatic deterministic proposals,
including an automatic eligible homoglyph commit without an author command, exact `/fixit`
thread scope, denied eligibility, and reconciliation after a successful push but failed reply.

Sketch (remove the review commit stage only after both replacement paths are verified):

```diff
--- a/src/ReviewForge.Service/Pipelines/PipelineDefinition.cs
+++ b/src/ReviewForge.Service/Pipelines/PipelineDefinition.cs
-        stages.AddRange([StageId.CompareFindings, StageId.AutoFixFindings, StageId.BeginRun]);
-        if (features.IncludeCommitFixes)
-            stages.Add(StageId.CommitFixes);
-        stages.AddRange([StageId.TriageThreads, StageId.PublishFindings, StageId.PersistRun]);
+        stages.AddRange([StageId.CompareFindings, StageId.AutoFixFindings, StageId.BeginRun,
+            StageId.TriageThreads, StageId.PublishFindings, StageId.PersistRun]);
```

```diff
--- a/src/ReviewForge.Core/Domain/ResolveCommandDetector.cs
+++ b/src/ReviewForge.Core/Domain/ResolveCommandDetector.cs
-    public const string Prefix = "/resolve";
+    public static readonly string[] Prefixes = ["/resolve", "/fixit"];   // Prefix recognition only; preserve exact commanded thread scope separately.
```

**Deletion gates:** after both commanded and automatic deterministic paths have behavioral parity,
remove their duplicated edit/commit code: `FixCommandDetector`, the commanded branch of
`AutoFixFindingsStage`, `CommitFixesStage`, and review-only private-checkout selection when no
review writes remain. Keep deterministic proposal generation and its author/rule eligibility.
Move or retain configuration responsibilities such as output mode, command enablement and edit
budgets until the replacement honors them; deleting a setting must not delete its behavior.

**Migration safety:** ship the routing migration first while `PushedFixPublisher`,
`PushedFixRecovery`, `PushedFixRecoveryService`, discovery recovery and the `PushedFixes` table
continue reconciling outstanding outcomes from both old fix paths. Test restart/retry behavior.
Only after a release has drained those outcomes, with evidence of no outstanding rows, may a
separate cleanup remove the old recovery code and drop the table in a new migration. Do not
schedule that deletion as an unconditional immediate step in this stack.

---

## PR 09 — `refactor: one publication path (draft + auto-approve)` (spike, then implementation)

**Why.** `PublishFindingsStage` (500 lines) and `DraftFindingPublisher` + `DraftReviewService` (≈570)
each own intent recording, reconciliation, head checks and comparison-before-write. Draft is already the
dashboard default.

**Confirmed target model:** every review persists as a draft. A "normal" review automatically
approves eligible Confirmed and Deterministic findings (actor `policy:auto`) and publishes them
through the shared publisher after the other publication gates pass. Unverified findings require
human approval. Rejected and Failed findings must not become eligible through an automatic decision.
`triage-threads`, the vote and the summary comment remain pipeline concerns.

Normal reviews still complete when verification is disabled; do not reject those submissions.
The current verifier records model findings as Unverified with reason `disabled`, so those
findings wait for human approval rather than publishing automatically. This is an intentional
publication behavior change. Eligible deterministic findings can still publish automatically.
Keep skipped runs unpersisted: "every review" here does not override the gate-termination rule.

**Readiness gate:** the redesign is in this stack, not a deferred follow-up. Complete the spike,
review its evidence and proposed design, and obtain separate explicit approval before implementing
the redesign. Plan confirmation does not satisfy this checkpoint.

Spike questions (answer before writing code):

1. Can thread updates for ReviewForge-owned threads ("new information" updates) go through the draft publisher?
   The current `DraftFindingPublisher` already has an owned-thread update path; verify its parity
   with normal publication, including reconciliation and ambiguous host-write outcomes.
2. Prove the confirmed approval policy: only eligible Confirmed and Deterministic findings may
   receive `policy:auto`; Unverified findings need human approval even when verification is
   disabled. Rejected and Failed findings stay ineligible. Define fail-closed handling for missing
   verification metadata, and test that an automated decision cannot satisfy a human-only gate.
3. Does the summary comment and vote need the publication outcomes synchronously? If so, publish
   inside the pipeline via the same publisher service (moved to Core behind a port).

Acceptance tests must cover mixed verification statuses, disabled verification, head-bound human
approval, owned-thread updates, ambiguous writes and reconciliation, plus summary/vote consistency
when some findings await approval. The spike must establish the summary/vote policy before its
implementation is approved.

Expected removals after spike approval and parity tests: `BeginDraftRunStage`/`BeginRunStage` and
`PersistDraftRunStage`/`PersistRunStage` pairs collapse into one each, and most of
`PublishFindingsStage` moves into the shared publisher.

---

## PR 10 — `perf(workspaces): measure pooled checkout reuse`

**Confirmed scope: telemetry only.** The reuse fast-path and the clone path record the same
tags today, so the pool's hit rate is unknown. Preserve the checkout pool and its configuration.

```diff
--- a/src/ReviewForge.Core/Workspaces/RepoCheckoutPool.cs
+++ b/src/ReviewForge.Core/Workspaces/RepoCheckoutPool.cs
@@ reuse fast-path
                 _Fs.SetLastWriteTimeUtc(path, DateTime.UtcNow);
                 CheckoutTelemetry.CheckoutAcquireMilliseconds.Record(
                     Stopwatch.GetElapsedTime(started).TotalMilliseconds,
-                    new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}});
+                    new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}, {"reused", true}});
                 return new RepoCheckout(path, new CheckoutLease(lockLease));
@@ clone path
                     _Sizes.RefreshCachedSize(repoPath);
 
                     CheckoutTelemetry.CheckoutAcquireMilliseconds.Record(
                         Stopwatch.GetElapsedTime(started).TotalMilliseconds,
-                        new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}});
+                        new TagList {{ReviewForgeTelemetry.TagKind, "pooled"}, {ReviewForgeTelemetry.TagWarmed, warmed}, {"reused", false}});
                     return new RepoCheckout(repoPath, new CheckoutLease(lockLease));
```

**Separate follow-up, outside this stack:** collect approximately two weeks of representative
measurements. Reuse below roughly 20% can motivate a proposal for mirror + private checkout per
run, but does not authorize removal. Compare acquire latency and operational costs as well, then
review the replacement design separately. The existing private path (`AcquirePrivateAsync`) is
an implementation candidate, not proof that the pool is unnecessary.

That future proposal may assess pooled leases, size caches, eviction policies/workers,
checkout limits and discovery warmup. None are deleted or disabled by PR 10.

---

## PR 11 — `docs: audit configuration and split the README`

1. **Coverage discipline (settled).** Keep the mandatory 95% line gate in every production-code
   test project across all operating systems; Architecture.Tests remains the documented exception.
   PRs 03, 04 and 07 may expose gaps after deleting well-covered code. Add meaningful tests for
   remaining behavior where needed; do not lower thresholds or preserve unused members solely
   for coverage. Delete obsolete implementation-specific tests with their removed code, but port
   lifecycle, security and behavioral contract tests to the replacement path. Any AGENTS.md update
   must preserve its existing coverage rule.

2. **Config surface: audit only.** Keep existing settings, defaults, binding and validation.
   Document candidate simplifications with their callers, operational purpose, compatibility cost
   and evidence needed for a future removal. Lack of known operator use alone is not evidence that
   a setting is safe to remove. Candidates to assess include `Persistence:JournalMode`,
   `Git:TargetedFetchEnabled`, `Review:TrivialDiffSkipEnabled`, `Review:GrepMaxMs`,
   `Review:GrepMaxLines`, `Discovery:WarmupConcurrency`, `Resolve:TriageBatchSize`,
   `Host:StaleShellMinutes` and the `Discovery:FailureBackoff*` pair. Configuration removal is
   outside this PR and requires a separately approved follow-up. This boundary does not undo
   the explicitly scoped configuration migrations in earlier PRs.

3. **README split.** Cut the README to what it is, how to run it, and links. Move the invariants into
   `docs/operations.md` and `docs/architecture.md`, and cite the tests that pin each invariant instead of
   restating them in prose.

---

## After the stack: feature work it unblocks

- **Multi-repo work items with sibling PRs.** The rules are already decided: siblings are evidence only,
  abandoned PRs are excluded, and an uncovered criterion blocks the vote. Add it in `fetch-pr-context`
  (directly linked work items → linked PRs) plus acceptance-criteria verdict evidence. This is much
  easier after 08 and 09 shrink the pipeline.
- **Quality loop.** Use dashboard approve/reject decisions and reasons as labels for per-rule
  acceptance rates, then a replay harness over fixed past PR heads to compare prompts and models.
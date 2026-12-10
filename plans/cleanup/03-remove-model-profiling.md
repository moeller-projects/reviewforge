# Plan 03 — Remove the retired model-profiling subsystem

| | |
|---|---|
| Branch | `cleanup/03-profiling` (suggested base `cleanup/02-config-shims`; ordering preference, not a dependency) |
| Commit | `refactor: remove retired model-profiling subsystem` |
| Risk | low: the code paths are unreachable on a fresh database |
| Size | ≈ −260 src, ≈ −1,600 test, −112 doc lines |

## Goal

Remove everything that reads, expires or serves `ModelProfiles`, `ModelCalls` and `ExecutionActivities`.
Keep the execution-finalized marker (`RunExecutions`) and its crash-recovery guarantees.

## Why it is dead

- New runs never write profiles. `ReviewWorkerTests.New_execution_does_not_write_legacy_profiles` proves it.
- The README says the next deployment requires a fresh database (legacy adoption was removed).
- On that fresh-database deployment the three tables are empty, so the endpoint and cleanup worker
  serve no live purpose. This is a deployment premise, not proof about arbitrary historical databases;
  recheck it before choosing the migration path. `RunExecutions` remains the sole completion authority
  after retirement, independently of diagnostics.

## Decision (settled 2026-12-10; clarified for implementation)

Every deployment target will use a fresh, empty database; no legacy profile records need preservation. Use **step 6b**:
remove the three tables from `InitialSqliteSchema.sql` and its `Down()` list, with no new migration. This does not claim
that no developer database has ever applied the initial migration; those databases are not rollout targets. If any
target environment may reuse an old database, stop and switch to the forward-migration path in step 6a.

## Steps

### 1. Move the raw-SQL helper out of the profiling partial

`SqliteFindingStore.Execution.cs` uses `ProfileCommand(...)`, which is defined in `SqliteFindingStore.Profiling.cs`.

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

Compare the helper body with the original `ProfileCommand` before deleting it, and copy it verbatim
if it differs.

### 2. Delete the source files

- [ ] `src/ReviewForge.Core/Profiling/ModelProfile.cs`
- [ ] `src/ReviewForge.Core/Ports/IModelProfileStore.cs`
- [ ] `src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.Profiling.cs`
- [ ] `src/ReviewForge.Service/Hosting/ModelProfileCleanupService.cs`
- [ ] `src/ReviewForge.Service/Hosting/ModelProfilingOptions.cs`
The `IModelProfileStore` implementation lives only on the deleted partial (`SqliteFindingStore.Profiling.cs:12`),
so no other declaration changes.

### 3. Unwire DI, options and the endpoint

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

`ModelProfilePage` is declared in `IModelProfileStore.cs` and has no other registrations, so deleting the
port removes it.

### 4. Tests: delete the ones covering dead code

- [ ] `tests/ReviewForge.Core.Tests/ModelProfilingTests.cs`
- [ ] `tests/ReviewForge.Service.Tests/ModelProfilingLifecycleTests.cs`
- [ ] `tests/ReviewForge.Service.Tests/ModelProfileEndpointTests.cs`
- [ ] `tests/ReviewForge.Infrastructure.Tests/ModelProfileStoreTests.cs`
- [ ] `tests/ReviewForge.Testing/FakeFindingStore.Profiling.cs`
- [ ] `tests/ReviewForge.Testing/LegacyModelProfileCollector.cs`
- [ ] `tests/ReviewForge.Testing/LegacyExecutionActivityCollector.cs`

### 5. Tests: port the ones that still guard live behaviour

**`FinalizedProfileReclaimTests.cs` → rename to `FinalizedExecutionReclaimTests.cs`.** It proves "a crash
after finalization but before the queue acknowledgement doesn't execute the run again". That still matters.

| Old | New |
|---|---|
| `Crash_after_profile_finalization_before_ack_does_not_execute_again` | `Crash_after_execution_finalization_before_ack_does_not_execute_again` |
| `new ModelProfileCollector(id)` + `FinalizeModelProfileAsync(...)` | `((IRunExecutionStore)store).FinalizeExecutionAsync(id, time.GetUtcNow(), ct)` |
| `detailState == 2` → `ExpireModelProfilesAsync` | drop the `detailState` case (expiry no longer exists); remove it from `[InlineData]` |
| `ReadModelProfileAsync` before/after JSON equality | assert `IsExecutionFinalizedAsync(id)` stays true and the `Runs` row is unchanged |
| `store.ThrowOnModelProfileRead` / `BeforeModelProfileRead`, `failure == "profile-read"` | `store.ThrowOnExecutionRead` / `BeforeExecutionRead`, rename the case to `"execution-read"` |

**`ReviewWorkerTests.New_execution_does_not_write_legacy_profiles`:** delete it. Once the tables are
gone, the property it guards can't be violated. Keep its `IsExecutionFinalizedAsync` assertion by
moving that one line into an existing successful-run test if none asserts it yet.

**`ExecutionReclaimTests.cs:40`:** `fake.ThrowOnModelProfileRead = true` → `fake.ThrowOnExecutionRead = true`.

**`RunExecutionStoreTests.Legacy_finalized_profiles_remain_recovery_markers_even_after_expiry`:** delete it.

**`FakeFindingStore.Execution.cs`:**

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

**`ArchitectureTests.cs`:**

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

Keep the `Assert.DoesNotContain(... "ModelProfileCollector" ...)` line in
`Execution_storage_uses_ports_and_retires_provider_recording_decorators`. It compares strings and still
protects against the decorators coming back.

### 6a. Schema: new migration (database already exists somewhere)

```bash
SERVICE_ROOT="$(pwd)/src/ReviewForge.Service"
dotnet ef migrations add DropModelProfiling \
  --project src/ReviewForge.Infrastructure --startup-project src/ReviewForge.Service \
  --output-dir Persistence/Migrations -- --contentRoot "$SERVICE_ROOT" --environment Production
```

EF generates an empty migration, because the tables are raw SQL outside the EF model. Fill it in:

```csharp
protected override void Up(MigrationBuilder migrationBuilder)
{
    migrationBuilder.Sql("""
        DROP INDEX IF EXISTS IX_ModelProfiles_Expiry;
        DROP TABLE IF EXISTS ExecutionActivities;
        DROP TABLE IF EXISTS ModelCalls;
        DROP TABLE IF EXISTS ModelProfiles;
        """);
}

protected override void Down(MigrationBuilder migrationBuilder)
{
    // Recreates empty tables only; dropped profile data is not restored.
    migrationBuilder.Sql("""
        CREATE TABLE ModelProfiles (
            RunId TEXT NOT NULL PRIMARY KEY, ProfileId TEXT NOT NULL,
            ObservedCalls INTEGER NOT NULL, Truncated INTEGER NOT NULL,
            Incomplete INTEGER NOT NULL, Finalized INTEGER NOT NULL,
            CompletedTicks INTEGER NULL, ExpiresTicks INTEGER NULL, Expired INTEGER NOT NULL DEFAULT 0,
            SchemaVersion INTEGER NOT NULL, SummaryJson TEXT NULL);
        CREATE TABLE ModelCalls (
            RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, CallId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
            PRIMARY KEY (RunId, Sequence), UNIQUE (CallId));
        CREATE TABLE ExecutionActivities (
            RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, ActivityId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
            PRIMARY KEY (RunId, Sequence), UNIQUE (ActivityId));
        CREATE INDEX IX_ModelProfiles_Expiry ON ModelProfiles (Expired, ExpiresTicks);
        """);
}
```

Copy the `Down` DDL from `Migrations/InitialSqliteSchema.sql` (around lines 75–100) rather than from this
plan if they differ.

- [ ] `dotnet ef migrations has-pending-model-changes …` reports no pending changes.
- [ ] Add a case to `tests/ReviewForge.Infrastructure.Tests/SqliteMigrationsTests.cs`: after migrating a temp
      database, none of the three tables exists.

### 6b. Schema: edit the initial schema (all deployment targets are fresh)

- [ ] Remove the `ModelProfiles`, `ModelCalls`, `ExecutionActivities` tables and `IX_ModelProfiles_Expiry` from
      `Migrations/InitialSqliteSchema.sql`.
- [ ] Remove the same three table names from `InitialSqliteSchema.Down()` in
      `20261205202635_InitialSqliteSchema.cs`. Leaving teardown unchanged would drop tables that were
      never created in the fresh target schema. Do not target an existing database; switch to 6a if that premise changes.
- [ ] In `SqliteMigrationsTests`, assert absence of all three tables after fresh initialization and
      repeated initialization. Keep the existing disposable-database down/reinitialize regression.
      Run the corresponding upgrade/absence checks for 6a too; neither path skips schema coverage.

### 7. Docs

- [ ] Delete `docs/model-profiling.md`.
- [ ] Update the raw-SQL schema inventory in `docs/database-migrations.md`; retain its rule against
      editing applied migrations and its backup-based production rollback procedure.
- [ ] `AGENTS.md`: in rule 9, drop "See `docs/model-profiling.md` for historical metadata profiles.", and remove
      `ModelProfiling` from the config-section list (it was kept in plan 01).
- [ ] `docs/dashboard.md`:
  - delete the `GET /reviews/{runId}/model-calls…` table row (≈ line 159)
  - delete "Historical metadata remains readable … compatibility behavior for missing profiles." (≈ 520–522)
  - delete "Already-finalized legacy profile markers remain recognized." (≈ 531)
  - in the transcript-removal procedure (≈ 578), remove `ModelProfiles`, `ModelCalls` and `ExecutionActivities` from the
    "Never drop" list (they no longer exist)
- [ ] `src/ReviewForge.Service/Dashboard/README.md`: delete "Legacy finalized profile markers remain recognized."
      (≈ 131) and the "legacy profiling reference" link (≈ 134).
- [ ] Dashboard wording (the null states themselves stay, since current code still produces them):
  - `Components/Dashboard/RunFindingCard.razor`: `null => "Unknown / legacy"` → `null => "Unknown"`
  - `Components/Pages/RunDetail.razor`: "(legacy or not yet captured)" → "(not captured)"
  - `Components/Dashboard/RunContextView.razor`: "for this legacy or not-yet-captured run" → "for this run"
  - `Components/Pages/Dashboard.razor:79`: "Legacy and gate-skipped history may …" → "Gate-skipped history may …"
  - update the matching assertions (`git grep -n "legacy" tests/ReviewForge.Service.Tests/Dashboard*`).

## Verification

```bash
git grep -n "ModelProfil\|ModelCall\|ExecutionActivit\|model-calls\|IModelProfileStore\|Core.Profiling" \
  -- src tests docs README.md AGENTS.md
# Review matches: historical migrations (6a), explicit absence/retirement assertions and release
# notes may name retired symbols. No live profiling implementation, registration or caller remains.
```

Manual check: start the service against a fresh database, run one review, then

```bash
sqlite3 work/reviewforge.db ".tables"      # no ModelProfiles / ModelCalls / ExecutionActivities
# With the configured trusted CA and API authentication, request the retired HTTPS route.
# GET https://localhost:9090/reviews/<runId>/model-calls must return 404; never bypass TLS verification.
```

## Acceptance criteria

- [ ] A run that finalized before an unacknowledged crash is still acknowledged without re-execution (ported test green).
- [ ] Reclaim-preflight read failures still leave the queue row reclaimable (ported test green).
- [ ] The `/model-calls` route no longer exists, and the dashboard doesn't call it.
- [ ] Fresh/repeated migration, table absence, snapshot coherence and disposable down/reinitialize
      checks pass. An applied baseline is never rewritten.
- [ ] Coverage gates still pass at 95%. If a project dips, add meaningful tests for remaining uncovered code in this PR.

## Risks & rollback

The only live behaviour touched is `IsExecutionFinalizedAsync`. The `RunExecutions` half of the query is
unchanged. Before deployment the code change can be reverted. Once a database has applied the
changed baseline, do not switch binaries against that file as if no schema changed: use a consistent
backup and compatible binary, following `docs/database-migrations.md`. A down migration is a disposable
schema test, not the production rollback procedure.

## PR description

> Removes the retired model-profiling subsystem (`ModelProfiles`/`ModelCalls`/`ExecutionActivities`, the
> `/reviews/{id}/model-calls` endpoint, the cleanup worker and `ModelProfiling` options). New runs stopped
> writing profiles and deployments require a fresh database, so all of it was unreachable. Crash-recovery
> tests were ported to the `RunExecutions` marker. **Breaking:** `GET /reviews/{id}/model-calls` now returns 404.

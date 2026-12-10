# Plan 05 — Make the SQLite queue the only queue

| | |
|---|---|
| Branch | `cleanup/05-sqlite-queue` (standalone off `main`; independent of plan 04) |
| Commit | `refactor(service)!: make the durable SQLite queue the only ingest queue` |
| Risk | low–medium: the default changes from in-memory to durable |
| Size | ≈ −120 src lines; the in-memory queue moves to the test project |

## Goal

Remove `Persistence:QueueMode`. Production always uses `SqliteReviewQueue` on the store's database. The in-memory
`ReviewQueue` stays available as a test double.

## Why

- SQLite is always there: the store, migrations and the durable queue table already exist ("one
  `__EFMigrationsHistory` owns the shared database, including the durable queue even when `QueueMode=Memory`").
- The default `Memory` mode loses queued and in-flight status on every restart. `Sqlite` mode is implemented,
  tested (`DurableQueueRestartTests`) and documented.
- Two modes mean two behaviours for status read-through, reclaim and capacity in every doc and test.

## Behaviour change (put it in the PR title and description)

- Queued runs survive restarts. A run that was executing when the process died is re-claimed once its
  10-minute lease expires, then acknowledged without re-execution if it had finalized (`RunExecutions`), or
  re-run from the start otherwise.
- `GET /reviews/{runId}` keeps showing `Queued` for unclaimed durable rows across restarts.
  Claimed rows and execution shells must be reported truthfully; do not call a stale lease a live worker.
- Capacity stays at 100. Both implementations default to 100 unclaimed rows.

## Steps

### 1. Production wiring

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
```

- [ ] If `NormalizeEnumConfiguration` has no other caller afterwards, delete it
      (`git grep -n NormalizeEnumConfiguration src`).

```diff
--- a/src/ReviewForge.Service/config.toml
+++ b/src/ReviewForge.Service/config.toml
 [Persistence]
 StoreConnectionString = "Data Source=./work/reviewforge.db"
-QueueMode = "Memory"
 JournalMode = "Wal"
```

- [ ] Also check `docker-compose.yml`, `src/ReviewForge.AppHost` and any `config.*.toml` for `QueueMode` or
      `Persistence__QueueMode` and remove them.

### 2. Move the in-memory queue into the test layer

`src/ReviewForge.Service/Queue/ReviewQueue.cs` contains `RunState`, `RunStatus`, the `QueueMode` enum, the
`ReviewQueue` class and `RunTracker`.

- [ ] Delete the `QueueMode` enum.
- [ ] Move the `ReviewQueue` class (it only depends on Core: `IReviewQueue`, `ReviewRequest`,
      `QueueRunSnapshot`, `EnqueueResult`) to `tests/ReviewForge.Testing/InMemoryReviewQueue.cs`, with namespace
      `ReviewForge.Testing` and type `InMemoryReviewQueue`. Keep its behaviour byte-for-byte.
- [ ] Keep `RunState`, `RunStatus` and `RunTracker` in the Service. Rename the file to `RunTracker.cs` if that
      reads better.
- [ ] Replace all concrete `ReviewQueue` references, including field/parameter types, target-typed
      constructors and service-resolution assertions. Search `git grep -n '\bReviewQueue\b' -- tests`.
      The inventory includes `DiscoveryServiceTests`, `DashboardQueryServiceTests`, `DraftReviewServiceTests`,
      `ReviewWorkerTests`, `ServiceTests` and these additional files:
      `DashboardEligibilityTests`, `SuggestedFixPublicationTests`, `DiscoverySnapshotTests`,
      `RunStatusReadThroughTests`, `RunDetailsServiceTests`, `TelemetryGaugeRegistrationTests`,
      `DashboardInventoryCacheTests`, `BrowserSessionTests`, `ReviewForgeMcpToolsTests`,
      `RunWorklistQueryServiceTests`, `FindingComparisonPublicationTests`, `ExecutionReclaimTests`, `QueueTests`,
      `FindingObservationWorkerTests`, `PushedFixRecoveryServiceTests`.

Use targeted edits and review the full concrete-type search. Replacing only `new ReviewQueue(`
misses `ReviewQueue _Queue = new()`, method signatures and DI lookups.

### 3. Update the tests that exercised the mode switch

| Test | Change |
|---|---|
| `ForcedReviewTests.Force_bypasses_only_unchanged_head_not_drafts` | Drop the `"Memory"` `[InlineData]` rows and the `queueMode` parameter; always initialize the SQLite file as the `"Sqlite"` branch does today; remove `environment.Set("Persistence__QueueMode", …)`. |
| `DurableQueueRestartTests` | Remove the `Persistence__QueueMode` set/reset (lines ≈ 29, 122, 147); update the summary comment. |
| `OptionsValidationTests.Undefined_numeric_enum_values_are_rejected_at_startup` | Remove `[InlineData("Persistence:QueueMode", "2")]`. |
| `OptionsValidationTests.Invalid_queue_mode_is_rejected_at_options_validation` | Delete. |
| `QueueTests` | Now tests `InMemoryReviewQueue` as a fake. Keep only the cases other tests rely on (capacity rejection, FIFO, acknowledge). |
| Host-level tests (`ReviewForgeFactory` users) | Explicitly swap `IReviewQueue` to `InMemoryReviewQueue` in the shared fake-host fixture. Keep durable host coverage in `DurableQueueRestartTests` and dedicated real-SQLite fixtures. |

`ReviewForgeFactory` is in `tests/ReviewForge.Service.Tests/ServiceTests.cs`. It replaces
`IPersistenceInitializer` with `FakePersistenceInitializer`; production startup ordering therefore
does not create queue tables for that fixture. Do not leave a real SQLite queue behind a fake initializer.
Dedicated durable fixtures must replace both queue and initializer with adapters using the same
isolated database path. Initialize explicitly before resolving a queue that is used before host start.
Keep startup/migration-failure regressions; do not delete them to make fake-host tests pass.

- [ ] Document and test the claimed-before-shell restart window. `TryGetQueued` currently excludes
      claimed rows, so status can return 404 until a run shell exists. Reuse the pending-row projection
      and add a narrow read-only run-ID lookup if the current port cannot address a claimed row;
      scanning a bounded global history page is not a reliable lookup. Keep the known request visible
      without fabricating a live execution; distinguish awaiting reclamation from running in existing
      explanatory status data. Test this window, unclaimed queued read-through and finalized recovery.

### 4. Docs

- [ ] README ≈ 128–133 (`GET /reviews/{runId}`): replace "with `Persistence:QueueMode=Sqlite` … lost on restart"
      with "queued and finalized runs stay visible across host restarts".
- [ ] README ≈ 323 (`Persistence:QueueMode` bullet): replace it with "The ingest queue is durable SQLite rows on the
      store's database file. Queued runs survive restarts and are re-claimed after the claim lease (10 min)."
- [ ] `docs/database-migrations.md` ≈ 13: "including the durable queue even when `Persistence:QueueMode=Memory`" →
      "including the durable queue".
- [ ] `AGENTS.md` ≈ 162–166: "so with `QueueMode=Sqlite` runs stay visible across restarts" → "so runs stay visible
      across restarts".
- [ ] `docs/dashboard.md` ≈ 528: delete "Memory-queue requests are lost on restart." and change "With
      `Persistence:QueueMode=Sqlite`, durable requests…" to "Durable requests…".

## Verification

```bash
git grep -n "QueueMode\|Persistence__QueueMode" -- src tests docs README.md AGENTS.md docker-compose.yml   # → nothing
git grep -n "class ReviewQueue\b" -- src     # → nothing
```

Manual check:

1. Start the service and submit two reviews quickly (the second stays `Queued` behind `WorkerCount=1`).
2. Kill the process while the first is running, then start it again.
3. The second review runs. The first is re-claimed after about 10 minutes, and either acknowledged (if it had
   finalized) or re-run. `GET /reviews/{id}` shows the right state throughout.

## Acceptance criteria

- [ ] There is no configuration path to an in-memory queue in production code.
- [ ] `DurableQueueRestartTests` and the SQLite rows of `ForcedReviewTests` pass.
- [ ] Shared fake hosts use an explicitly fake queue; real durable fixtures use a real initializer on
      the same database. All concrete `ReviewQueue` callers are migrated.
- [ ] Known requests remain visible through the claimed-before-shell restart window without falsely
      reporting a live worker. Plan 06 then fences stale attempts and acknowledgement.
- [ ] The Service coverage gate passes (the moved class no longer counts towards Service coverage).

## Risks & rollback

- SQLite write contention: every enqueue and claim is now a write transaction. With WAL and the small volume
  expected for this service, validate contention rather than asserting it cannot occur. Keep
  `Persistence:JournalMode = "Wal"` on local disk; the `Delete` option remains available where required.
- Before reverting to a Memory-mode binary, stop submissions/workers and drain or explicitly export
  pending durable work under an operator-approved hand-off. A code revert alone does not resume SQLite
  rows in Memory mode; preserve the database and document outstanding requests rather than silently
  abandoning accepted jobs. Respect any later lease/schema migration compatibility requirements.

## PR description

> **Behaviour change:** the ingest queue is always the durable SQLite queue; `Persistence:QueueMode` is removed.
> Queued runs now survive restarts and are re-claimed after the 10-minute lease. The former in-memory queue
> moved to `ReviewForge.Testing` as `InMemoryReviewQueue` for unit tests.

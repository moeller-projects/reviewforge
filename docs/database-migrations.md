# SQLite migrations

ReviewForge applies pending EF Core migrations at startup, before hosted workers and HTTP
traffic start. Both SQLite adapter constructors also initialize the schema before they can
be used independently. A migration failure stops startup; there is no fallback schema engine.

## Schema ownership

One `__EFMigrationsHistory` owns the shared database, including the durable queue even when
`Persistence:QueueMode=Memory`. Initial schema files live under
`src/ReviewForge.Infrastructure/Persistence/Migrations/`.

- The EF model and snapshot describe `Runs`, `Findings`, `PushedFixes` and `ResolveActions`.
- Migrations also explicitly own the raw-SQL tables: `FindingDecisions`, `ModelProfiles`,
  `ModelCalls`, `ExecutionActivities`, `RunExecutions` and `QueuedRuns`.
- Operational SQL remains in use for queue claims, conditional updates, JSON and ranked queries.
  Changing the schema mechanism does not replace those operations with tracked entities.
- Retired `SessionTranscripts` and `SessionTranscriptMessages` tables, when present in an old
  database, are recognized and left untouched. Fresh databases do not create them.

`InitialSqliteSchema.sql` is a frozen baseline. Its `IF NOT EXISTS` statements support the
one-time adoption path; they are not a pattern for silently skipping future migrations.
**Add a new migration for every later schema change. Do not edit an applied migration or its SQL resource.**

## First startup with an existing database

Back up the database before deploying this version. Stop every service instance before an
upgrade and take a consistent SQLite backup, including any outstanding WAL state.

When no migration has been recorded, startup validates the existing table names, columns,
SQLite types, required nullability, primary keys and existing index definitions against the
frozen baseline. Conflicting or unexpected uniqueness constraints are rejected. It accepts
supported legacy store schemas, queue-only files and recognized retired transcript schemas.
Unknown tables or incompatible shapes fail visibly instead of being stamped as current.

The compatibility transaction adds only historical columns/tables/indexes and preserves
existing rows. It retains the old UTC-tick backfill, commanded-fix AI attribution, publication
flags and durable completion records. The initial EF migration then records the baseline.
Cancellation during a backfill rolls back its compatibility transaction. An interruption
before the history entry is safe to retry. Once migration history exists,
the legacy upgrader never runs again; EF applies only pending migrations. Histories from a
newer or incompatible binary are rejected rather than downgraded.

Do not run `EnsureCreated`, manually insert migration-history rows, delete the database, or
apply the initial script directly to an unversioned file. Use application startup for its
first adoption: plain EF CLI execution does not invoke the application's legacy validator
and backfills.

## Add a schema change

Use the .NET 11 SDK and matching `dotnet-ef` 11.0.0 tooling. The private
`Microsoft.EntityFrameworkCore.Design` dependency and design-time factory let tooling work
without starting the host or reading provider credentials.

From the repository root:

```bash
dotnet ef migrations add DescriptiveName \
  --project src/ReviewForge.Infrastructure \
  --startup-project src/ReviewForge.Infrastructure \
  --output-dir Persistence/Migrations

dotnet ef migrations has-pending-model-changes \
  --project src/ReviewForge.Infrastructure \
  --startup-project src/ReviewForge.Infrastructure
```

For EF entities, update `FindingStoreDbContext` first and inspect the generated migration.
For raw-SQL tables, add the schema operations explicitly in the new migration: EF cannot
infer changes to tables absent from its model. Keep the queue and store on the same history.
The design-time connection defaults to `reviewforge.db`; scaffolding does not migrate it.
Do not issue `database update` against that default accidentally.

Test fresh creation, upgrades from a populated previous schema, repeated startup and failure
recovery. The Infrastructure tests also check snapshot coherence and apply a test-only future
migration to exercise the pending-migration path. All production coverage gates still apply.

## Failed startup and migration locks

ReviewForge leaves failed migrations visible and preserves their history. SQLite's EF
migration lock can survive a killed process; startup bounds its wait to 30 seconds. It never
steals or clears an existing lock automatically.

If startup times out:

1. Stop all instances and migration tools using this database.
2. Back up the database and establish that no migration is still running.
3. Inspect the error, schema and `__EFMigrationsHistory`. Repair the actual cause first.
4. Only for a confirmed abandoned lock, use an operator-controlled SQLite client to run:

   ```sql
   DELETE FROM "__EFMigrationsLock";
   ```

5. Restart the service and verify `/health`.

Do not clear locks during concurrent startup. Do not run a down migration to roll back a
production deployment: initial teardown drops the owned tables. Restore a consistent backup
and a compatible binary when rollback is necessary.

References:

- [EF Core: applying migrations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying)
- [SQLite provider limitations and migration locking](https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations)

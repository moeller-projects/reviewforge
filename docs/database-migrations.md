# SQLite migrations

For operators deploying a database and contributors changing its schema. Operators should
start with [fresh-database deployment](#fresh-database-deployment); contributors should use
[add a schema change](#add-a-schema-change). Do not execute migration or disposal commands
against a deployed database without an approved backup and maintenance procedure.

ReviewForge awaits pending EF Core migrations through `PersistenceStartupTask`, after
workspace preparation and before workers and HTTP traffic start. The host registers its
shutdown handlers first, so startup cancellation reaches the migration. Store and queue
constructors do no database IO. Standalone callers
must await `SqliteDatabaseInitializer.InitializeAsync` before using them. A migration failure
stops startup; there is no fallback schema engine.

## Schema ownership

One `__EFMigrationsHistory` owns the shared database, including the durable queue. Initial
schema files live under
`src/ReviewForge.Infrastructure/Persistence/Migrations/`.

- The EF model and snapshot describe `Runs`, `Findings`, `ResolveActions` and `ResolvePushIntents`. The historical initial migration creates `PushedFixes`; `DropPushedFixes` removes it. No current service or store code reads or writes that retired table.
- `ResolvePushIntents` has no foreign key to run history. Pruning keeps a run while its push is unknown or its confirmed replies/summary are incomplete; completed intent rows are pruned with that run.
- Lease fencing reuses the existing queue columns; no schema migration is required for fencing.
  Legacy `PushUnconfirmed` outcomes in existing action rows and their runs are retained until
  explicit disposition. Older binaries cannot parse that outcome: stop writers, preserve
  pending/uncertain evidence, and assess binary/data compatibility before rollback.
- Migrations also explicitly own the raw-SQL tables: `FindingDecisions`, `ModelProfiles`,
  `ModelCalls`, `ExecutionActivities`, `RunExecutions` and `QueuedRuns`.
- Operational SQL remains in use for queue claims, conditional updates, JSON and ranked queries.
  Changing the schema mechanism does not replace those operations with tracked entities.
- Migrations do not create or delete retired `SessionTranscripts` or
  `SessionTranscriptMessages` tables. New executions have no database transcript storage;
  opt-in local `AgentTrace` files do not change the schema.

`InitialSqliteSchema.sql` creates the original fresh schema. **Add a new migration for every later
schema change. Do not edit an applied migration or its SQL resource.**
`DropPushedFixes` deletes the retired table and its rows; this migration is approved only
for a deployment baseline where every target environment starts with a fresh database. If any
target may reuse a database containing legacy rows, stop and re-evaluate before deployment.

## Fresh-database deployment

This version intentionally does not adopt pre-migration databases. For the next deployment,
stop the service, preserve a backup of the old database and point configuration at a **new,
empty database file**. ReviewForge never deletes or resets the old file automatically.
Old owned tables without EF migration history cause migration failure, not silent adoption.

After the initial deployment, application startup and `dotnet ef database update` use the
same EF migration path. Back up before later upgrades. Do not run `EnsureCreated` alongside
migrations or manually insert migration-history rows.

## Add a schema change

Use the SDK selected by [global.json](../global.json). EF runtime/design packages are pinned
to 11.0.1 in [Directory.Packages.props](../Directory.Packages.props); use matching `dotnet-ef`
tooling. There is no checked-in local tool manifest. If the global tool is not installed:

```bash
dotnet tool install --global dotnet-ef --version 11.0.1
```

If already installed at another version, use
`dotnet tool update --global dotnet-ef --version 11.0.1` instead. Review global-tool changes
if other repositories share that installation. The Service already has a private
`Microsoft.EntityFrameworkCore.Design` dependency and a design-time factory; tooling does
not start the host or require ADO/model credentials.

Runtime and tooling share TOML/environment/argument loading and resolve relative SQLite
paths against the explicit application content root. Tooling requires an **absolute**
`--contentRoot` after `--`; it never guesses a database from its current working directory.
Use the same environment
as the service (`--environment Production`, for example) when selecting environment TOML.
Absolute SQLite file URIs and in-memory sources are preserved. Relative disk file URIs are rejected;
use a filesystem path instead so runtime and tooling cannot resolve different databases.
Unlike runtime workspace preparation, EF tooling does not create missing database directories.
For the unmodified shipped path, that parent is `src/ReviewForge.Service/work`; create the
parent of the actual configured path before applying migrations.

From the repository root (Bash; set the equivalent absolute path in other shells):

```bash
SERVICE_ROOT="$(pwd)/src/ReviewForge.Service"
dotnet ef migrations add DescriptiveName \
  --project src/ReviewForge.Infrastructure \
  --startup-project src/ReviewForge.Service \
  --output-dir Persistence/Migrations \
  -- --contentRoot "$SERVICE_ROOT" --environment Production

dotnet ef migrations has-pending-model-changes \
  --project src/ReviewForge.Infrastructure \
  --startup-project src/ReviewForge.Service \
  -- --contentRoot "$SERVICE_ROOT" --environment Production

# Apply only after confirming the database path, backup, and maintenance window.
# Ensure the selected database's parent directory exists; tooling does not prepare the workspace.
dotnet ef database update \
  --project src/ReviewForge.Infrastructure \
  --startup-project src/ReviewForge.Service \
  -- --contentRoot "$SERVICE_ROOT" --environment Production
```

For EF entities, update `FindingStoreDbContext` first and inspect the generated migration.
For raw-SQL tables, add the schema operations explicitly in the new migration: EF cannot
infer changes to tables absent from its model. Keep the queue and store on the same history.
Scaffolding reads configuration but does not open or migrate the configured database.
Environment overrides use `Persistence__StoreConnectionString`; explicit EF `--connection`
overrides remain available. Use an absolute database path for such an override.

Test fresh creation, upgrades from a populated previous schema, repeated startup and failure
recovery. The Infrastructure tests also check snapshot coherence and apply a test-only future
migration to exercise the pending-migration path. All production coverage gates still apply.

## Failed startup and migration locks

ReviewForge leaves failed migrations visible and preserves their history. It imposes no
fixed whole-upgrade deadline: a legitimate migration may take longer than 30 seconds. SQLite
busy waits follow the configured connection string's `Default Timeout`; EF migration-lock
waiting and migration execution honor the caller's cancellation token. Startup never steals
or clears a lock automatically.

If startup cannot acquire a migration lock:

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

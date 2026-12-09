# SQLite migrations

ReviewForge awaits pending EF Core migrations through `PersistenceStartupTask`, after
workspace preparation and before workers and HTTP traffic start. The host registers its
shutdown handlers first, so startup cancellation reaches the migration. Store and queue
constructors do no database IO. Standalone callers
must await `SqliteDatabaseInitializer.InitializeAsync` before using them. A migration failure
stops startup; there is no fallback schema engine.

## Schema ownership

One `__EFMigrationsHistory` owns the shared database, including the durable SQLite queue.
Initial schema files live under
`src/ReviewForge.Infrastructure/Persistence/Migrations/`.

- The EF model and snapshot describe `Runs`, `Findings`, `PushedFixes` and `ResolveActions`.
- Migrations also explicitly own the raw-SQL tables: `FindingDecisions`, `RunExecutions`
  `QueuedRuns` and `FixContinuations`.
- Operational SQL remains in use for queue claims, conditional updates, JSON and ranked queries.
  Changing the schema mechanism does not replace those operations with tracked entities.
- Migrations do not create or delete retired `SessionTranscripts` or
  `SessionTranscriptMessages` tables. New executions have no transcript storage.

`InitialSqliteSchema.sql` creates a fresh database. **Add a new migration for every later
schema change. Do not edit an applied migration or its SQL resource.**

The next migration retires diagnostic profiling tables after copying finalized completion
markers into `RunExecutions`. Existing completion timestamps are preserved; a finalized
profile without a timestamp uses zero ticks (unknown time), not a fabricated completion time.
Expired or incomplete diagnostics still preserve finalization; unfinished profiles do not.
Downgrading this migration recreates empty diagnostic tables only and leaves completion
markers intact. It cannot restore discarded diagnostics. Back up or export required data
before upgrading; never run old and new binaries concurrently.

`AddFixContinuations` adds operational AutoFix selections and revision-fenced progress,
including exact command anchors/timestamps and rendered publication intents. It stores no
model conversation, prompts or credentials. Checkpoints may precede the run shell, so there
is no run foreign key. Pending checkpoints protect the run and its findings from history
pruning; completed checkpoints are deleted with prunable run history. Run IDs compare
case-insensitively to match both EF and raw-SQL GUID encodings. Execution markers remain
independent and are not deleted by checkpoint retention. Downgrade drops checkpoint data;
drain pending continuations before a production downgrade.

Review-origin routing also freezes bounded source publication inputs in selection JSON and records
source-summary attempts, exact target bindings and source persistence in progress JSON. Plain
command-output intent, attempt and delivery are separate from immutable preparation status:
`Skipped`/`Failed` alone do not complete or make a delivery obligation prunable. Live durable
queue rows also protect source history through the completion-marker/acknowledgement gap,
even after every output is delivered. Fresh, unstarted
work can be explicitly abandoned when its pinned source is superseded; started/canonical output
still requires its existing recovery evidence. These additions need no new checkpoint columns.

`AddFixThreadScope` adds nullable `QueuedRuns.FixThreadId`. Null retains the ordinary request
behavior; a positive value scopes a review-origin `/fixit` to that exact authorized thread across
queue restart, discovery, manual submission and retry. A count limit is never authorization.
Drain scoped requests before downgrade: removing the column loses their authorization scope.
The active `PushedFixes` table and legacy reconciliation are not removed.

`AddResolveReplyAttempt` adds a durable `ResolveActions.ReplyAttempted` fence, defaulting
existing rows to false. Managed replies persist it before writing to the host. A retry
requires exact current-bot reply evidence or canonical reply confirmation; it never clears
the fence or replaces an unreplied outcome. Drain pending replies before downgrading, which
removes this ambiguity protection.

Checkpoint commit recovery distinguishes pre-push abandonment from unknown push outcomes.
Only an absent canonical batch with all items still before `PushPending` proves no push was
attempted. `PushNotAttempted` preserves any local commit/publication bindings and the complete
failure-reply body; it remains retained until that reply is confirmed. Canonical intent or a
crossed push boundary instead requires positive ancestry evidence, never a blind repush.

## Fresh-database deployment

This version intentionally does not adopt pre-migration databases. For the next deployment,
stop the service, preserve a backup of the old database and point configuration at a **new,
empty database file**. ReviewForge never deletes or resets the old file automatically.
Old owned tables without EF migration history cause migration failure, not silent adoption.

After the initial deployment, application startup and `dotnet ef database update` use the
same EF migration path. Back up before later upgrades. Do not run `EnsureCreated` alongside
migrations or manually insert migration-history rows.

## Add a schema change

Use the .NET 11 SDK and matching `dotnet-ef` 11.0.0 tooling. The Service's private
`Microsoft.EntityFrameworkCore.Design` dependency and design-time factory let tooling work
without starting the host or requiring ADO/model credentials.

Runtime and tooling share TOML/environment/argument loading and resolve relative SQLite
paths against the explicit application content root. Tooling requires an **absolute**
`--contentRoot` after `--`; it never guesses a database from its current working directory.
Use the same environment
as the service (`--environment Production`, for example) when selecting environment TOML.
Absolute SQLite file URIs and in-memory sources are preserved. Relative disk file URIs are rejected;
use a filesystem path instead so runtime and tooling cannot resolve different databases.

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

# Apply the configured database's pending migrations without starting the service.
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

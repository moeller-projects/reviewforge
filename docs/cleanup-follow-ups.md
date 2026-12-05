# Cleanup follow-ups

Developer notes for the cleanup audit. The correctness fixes and responsibility extractions
are implemented separately; the items below remain follow-ups.

## Unused adapter members: finding 4

These internal members have no production callers. Keep them unchanged for now, as requested:

| Member | Current file | References |
|---|---|---|
| `PatchModelIfNotSet` | `src/ReviewForge.Infrastructure/Chat/OpenAIClientExtensions.cs` | Dedicated tests in `OpenAIAdapterHelperTests.cs` only |
| `OpenAIApiTypeChatCompletions` | `src/ReviewForge.Infrastructure/Chat/OpenAIClientExtensions.cs` | No callers |
| `ToResponseTokenUsage` | `src/ReviewForge.Infrastructure/Chat/ResponsesResponseMapper.cs` | Dedicated test in `ResponsesToolMappingTests.cs` only |

A future cleanup can delete these members and only their dedicated tests. Preserve
`ToUsageDetails`: it converts actual provider responses and is used in production.
Search again before deletion because callers can change. Run the Infrastructure suite
with its coverage gate afterward. This does not justify removing the OpenAI dependency
or other response mappings.

## Responsibility boundaries

The adapter keeps transport orchestration; request mapping, response mapping and streaming
translation live in separate internal modules. The raw-options callback must still receive
the actual adapter, not a mapper or another client.

`SqliteFindingStore` remains the EF Core adapter. Schema initialization is separate from
run/finding queries; pushed-fix and resolution persistence are grouped in partial files.
These partial files share one implementation, not extra repository layers.

`DraftFindingPublisher` owns host-write intents, durable publication outcomes and read-only
reconciliation. `DraftReviewService` keeps public request validation, approval checks, PR
claims and comparison orchestration. `PushedFixPublisher` owns announcements recovered from
confirmed push records; `PushedFixRecovery` confirms uncertain records using remote ancestry.
Discovery also runs a claim-protected recovery-only pass before new-review eligibility and
bot-head suppression, so the bot's own head cannot strand an accepted push. That pass uses
a private checkout and creates no review execution or new commits. Neither recovery module
retries a push.

Do not add pass-through wrapper classes to make a file shorter. Extract a complete job with
its validation and failure handling. A sizeable mapping module is preferable to spreading
one conversion across many tiny classes.

## EF Core migrations at startup

**Possible, but not enabled by this cleanup.** The current initializer upgrades existing
SQLite files with guarded additive schema changes. There is no EF migration history or
model snapshot yet. Calling `Database.MigrateAsync()` alone would not adopt those databases
safely: an initial create migration could collide with existing tables.

A safe conversion needs a separate compatibility change:

1. Capture the current schema in an initial migration and model snapshot, including an
   explicit ownership decision for raw-SQL profile/execution tables and the separately
   initialized durable queue tables.
2. Define a one-time adoption path for existing files. Validate and upgrade recognized
   legacy schemas before recording their baseline; never stamp an arbitrary database as
   current. Preserve existing rows and data backfills, including UTC sort ticks and AI-fix
   attribution.
3. Test empty databases, queue-only databases, supported older schemas and populated current
   databases. Verify reopening, interruption recovery and repeated startup without data loss.
4. Apply pending migrations with `await db.Database.MigrateAsync()` during startup, **before
   workers and HTTP requests can use the database**. Let a migration failure stop startup.
   Do not run `EnsureCreated` alongside migrations and do not delete/recreate an existing file.
5. Back up the database before deployment and document recovery for SQLite's migration lock.
   A terminated migration can leave an abandoned `__EFMigrationsLock` row. Do not clear locks
   automatically while another process could be migrating.

For this application's documented single-instance deployment, startup migration can be a
reasonable choice. A separate migration bundle remains preferable when deployments require
schema review or coordinated rollouts. EF migrations do not eliminate purposeful SQL for
queue claims, immediate transactions, window functions or SQLite JSON queries.

References:

- [EF Core: applying migrations](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying)
- [SQLite provider limitations and migration locking](https://learn.microsoft.com/en-us/ef/core/providers/sqlite/limitations)

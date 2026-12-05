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
retries a push. Discovery reports recovery separately from new-review enqueue/skip results;
the dashboard shows the latest completed sweep's recovery snapshot.

Do not add pass-through wrapper classes to make a file shorter. Extract a complete job with
its validation and failure handling. A sizeable mapping module is preferable to spreading
one conversion across many tiny classes.

## EF Core migrations at startup

Startup explicitly awaits pending EF migrations before workers and HTTP traffic begin;
store and queue constructors do no database IO. Runtime and EF tooling share configuration.
The next deployment requires a fresh database: legacy adoption has been removed. Store,
audit and queue tables share one migration history.

See [SQLite migrations](database-migrations.md) for schema ownership, backups, adding a new
migration and abandoned-lock recovery. Finding 4 above remains intentionally deferred.

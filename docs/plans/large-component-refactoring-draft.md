# Large-component refactoring draft

For maintainers choosing the next behavior-preserving refactoring slices. This is the
source-backed candidate inventory and initial draft approach. The separate
[execution plan](large-component-refactoring-execution.md) covers the requested wave-one/two
scope; the [ledger](large-component-refactoring-progress.md) records implementation, static reviews,
and outstanding runtime verification.

## Baseline and scope

- Branch: `refactor/extract-large-components`, created from local
  `chore/read-discovery-sweep-worker` at `13614eb2`. Its local and remote-tracking refs
  matched when inspected; no remote fetch was performed.
- Scanned hand-written C# and Razor source for large files and block methods, excluding
  build output and migrations. Read the candidates below, relevant contracts, construction
  sites, and representative callers/tests. This is not a full correctness/security audit.
- Sizes below are physical file lines, including comments, blank lines, and supporting
  types. Method spans include signatures and comments. They identify places to inspect;
  they are not complexity scores or refactoring targets by themselves.
- Runtime model: one Service per database, a bounded queue of 100, configurable concurrent
  workers, concurrent discovery, and separate PR/queue-attempt ownership. Refactoring must
  preserve these lifetimes rather than introduce new shared mutable state.
- No production code, configuration, schema, dependencies, or tests changed during analysis.
  Builds, tests, restores, live ADO operations, and browser checks were not run.

## Follow the discovery example

The useful precedent is the current implementation, not just its execution ledger:

- [DiscoveryService](../../src/ReviewForge.Service/Discovery/DiscoveryService.cs#L29)
  keeps the sweep entry point, recovery-before-discovery ordering, reporting, and retention.
- [DiscoveryCandidateEvaluator](../../src/ReviewForge.Service/Discovery/DiscoveryCandidateEvaluator.cs#L22)
  assesses candidates without scheduling or external writes.
- [DiscoveryRunScheduler](../../src/ReviewForge.Service/Discovery/DiscoveryRunScheduler.cs#L38)
  owns the atomic claim/track/enqueue unit and rollback, with a separate batch per sweep.
- [DiscoveryWarmup](../../src/ReviewForge.Service/Discovery/DiscoveryWarmup.cs)
  owns optional warmup work and its sweep-scoped completion.

Apply the same rule elsewhere: keep a recognizable coordinator; extract components that
own a real responsibility and its state. Do not scatter one transaction, ownership lifetime,
publication attempt, or cancellation policy across unrelated helpers.

## Highest-value candidates

Priority means refactoring value, not defect severity. These are maintainability findings;
this report does not establish a functional defect in each candidate. Proposed names are
illustrative, not commitments to create every listed class.

### 1. PublishFindingsStage — first recommended slice

**Evidence:** [PublishFindingsStage.cs:32](../../src/ReviewForge.Core/Pipeline/Stages/PublishFindingsStage.cs#L32).
The file has 343 lines; `ExecuteAsync` spans 284. It selects publication targets, handles
legacy and semantic dedupe, reconciles reopened threads, fans out inline/general posts,
updates existing threads, audits successful writes, publishes the summary, and chooses votes.

**Why:** deciding what to publish is mixed with performing irreversible host writes and
computing the final review outcome. Changes to one policy require understanding the whole
write sequence and its partial-failure bookkeeping.

**Draft shape:** extract a pure `FindingPublicationPlan` builder for target classification,
then a concrete finding-publication component for posts/replies and audit. Keep summary/vote
completion as a named stage-local method initially; extract it only if it remains substantial.
`ExecuteAsync` should read as plan, guard, publish findings, publish completion. Reuse existing
`FindingPublication`, `CommentFormatter`, and `PublishGuardChecks` rather than replace them.

**Reach and proof:** `StageCatalog` construction; publication cases currently in
`PipelineTests.cs`, plus `AutoFixPublishTests.cs`, `CompareFindingsStageTests.cs`, and
`ExternalWriteBoundaryTests.cs`. Keep end-to-end stage assertions for the concurrency cap,
summary-after-findings ordering, claim/head loss, cancellation-before-first-write, reopened
threads, and successful mappings surviving later failure. Cancellation intentionally changes
policy after admission to the write set; extraction must not silently change that.

### 2. ReviewWorker — separate hosting from one run attempt

**Evidence:** [ReviewWorker.cs:51](../../src/ReviewForge.Service/Reviews/ReviewWorker.cs#L51).
The file has 298 lines; `ProcessQueueAsync` spans 197. A single loop body owns heartbeat
startup, finalized-run preflight, PR-claim transfer, pipeline execution, terminal status,
failure persistence, acknowledgement, disposal, and exact-owner release.

**Why:** hosting/consumer concerns and a per-delivery lifecycle are intertwined. Nested
`finally` blocks are necessary for safety but make ownership and failure precedence hard
to inspect. `QueueLeaseHeartbeat` already exists; another heartbeat abstraction is unnecessary.

**Draft shape:** keep consumer-group management and queue iteration in `ReviewWorker`.
Extract one concrete per-attempt execution component, with named preflight, execution,
completion, and cleanup methods. Keep its context, ownership flag, tokens, and heartbeat
in one attempt-local object. Do not move those fields onto a singleton executor. Keep
completion/failure persistence together until a separate writer earns its interface.

**Reach and proof:** hosted-service wiring in `ServiceCollectionExtensions.Pipeline.cs`,
worker construction in tests, `ReviewWorkerTests.cs`, `ReviewWorkerLeaseLifetimeTests.cs`,
`ExecutionReclaimTests.cs`, `FinalizedProfileReclaimTests.cs`, `DurableQueueRestartTests.cs`,
and observation/trace lifecycle tests. Preserve failed-preflight non-acknowledgement,
no persistence after gate skip, completion-marker authority, independent bounded failure
writes, cleanup ordering, and stale-attempt fencing. This is a high-risk extraction.

### 3. DraftReviewService and DraftFindingPublisher — finish the command separation

**Evidence:** [DraftReviewService.cs:62](../../src/ReviewForge.Service/Api/DraftReviewService.cs#L62)
contains query projection, comparison, legacy publication, approved/versioned publication,
and reconciliation in a 342-line file.
[DraftFindingPublisher.PublishRowsAsync:49](../../src/ReviewForge.Service/Api/DraftFindingPublisher.cs#L49)
spans 148 lines inside an already-extracted 219-line component.

**Why:** the public service still coordinates several distinct operations, while the
publisher couples batch iteration to one finding's durable-intent lifecycle. Moving more
code into the publisher without separating that lifecycle would only relocate the long method.

**Draft shape:** keep `DraftReviewService` as the REST/MCP facade. Extract draft query/projection
and comparison-refresh operations; keep existing `DraftFindingPublisher` as the write owner.
Within it, separate batch preparation from a single finding's publication attempt, keeping
intent creation, external-call-started state, confirmation, and prewrite cleanup together.
Keep legacy publish-all and technician selection validation explicit: their contracts differ.

**Reach and proof:** `Endpoints`, `ReviewForgeMcpTools`, singleton composition in
`ServiceCollectionExtensions.Mcp.cs`, `DraftReviewServiceTests.cs`,
`FindingComparisonPublicationTests.cs`, `TechnicianEndpointTests.cs`, and MCP tests.
Preserve claimed rereads, approval versions, current-head checks, comparison before intent,
read-only reconciliation, partial results, and the distinction between Failed, Unknown,
and NotAttempted. Never reuse ordinary-review publication wholesale: its cancellation and
recovery contracts differ from explicit draft publication.

### 4. RepoReadTools — consolidate bounded search mechanics

**Evidence:** [Grep:222](../../src/ReviewForge.Core/Reasoning/RepoReadTools.cs#L222)
and [FindReferences:351](../../src/ReviewForge.Core/Reasoning/RepoReadTools.cs#L351)
span 124 and 112 lines in a 533-line file. Both implement traversal, deny/size checks,
line streaming, cancellation, time/line budgets, and result aggregation.

**Why:** search safety and budget handling are duplicated across two tools with different
matching/output policies. These paths can drift when another guard or budget changes.

**Draft shape:** keep tool signatures/descriptions in `RepoReadTools`. Extract one concrete
repository search component that owns safe enumeration and per-call scanning state. Keep
regex matching, identifier matching, and output formatting as distinct operations; do not
build a generic query engine. Preserve the existing `ReadLinesSafe` test seam and authoritative
`RepoPathGuard`. Do not accidentally standardize different budget-edge behavior during a move.

**Reach and proof:** agent tool construction, `ReviewOptions` defaults referencing public
constants, `RepoReadToolsTests.cs`, and agent/enrichment tests. Check symlinks, denied targets,
excluded directories, binary/oversized files, regex fallback, cancellation, truncation markers,
and changed-file exclusion from returned references.

### 5. HashLineEditor — separate pure edit-session mechanics first

**Evidence:** [HashLineEditor.cs:18](../../src/ReviewForge.Core/Shared/Editing/HashLineEditor.cs#L18)
has 642 lines. Snapshot/cache work starts at `ReadRawLines:362`, atomic writes at `WriteAtomic:441`,
and edit-range tracking at `RecordSession:572`. Public methods also format tool responses.

**Why:** filesystem authorization and writes, byte-exact snapshots, line/hash caching,
line-ending policy, session-coordinate tracking, and presentation share one class. The
existing `LineEditEngine` already owns edit resolution; do not duplicate that separation.

**Draft shape:** extract an internal snapshot/content component and a pure session-change
tracker. Keep tool methods and guarded filesystem operations in `HashLineEditor` initially.
That reduces mixed responsibilities without casually expanding Core's deliberate direct-IO
exception. A later guarded-IO extraction would require explicitly reviewing/updating the
`IWorkspaceFs` scope note and agent instructions, not merely moving calls into a utility.

**Reach and proof:** `NativeReviewAgent`, `ApplyFixesStage`, `VerifyBuildStage`, `ResolveState`,
`FixPassResult`, `HashLineEditorTests.cs`, and `ResolveStageBoundaryTests.cs`. Existing tests
also reflect into private IO helpers; migrate those assertions to meaningful component or
facade behavior rather than preserve obsolete private methods for coverage. Preserve exact
reverts, hash-cache invalidation, mixed-ending refusal, writable-set authorization, symlink
checks, atomicity, and temp cleanup. File size alone does not justify doing this first.

## Follow-up candidates

### 6. NativeReviewAgent — separate construction from execution

[NativeReviewAgent.cs:91](../../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs#L91)
combines profile-specific prompt/tool composition with the chat middleware pipeline.
The 489-line file also contains usage accumulation and two nested chat decorators
([line 361](../../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs#L361)).

Extract concrete tool-set construction and the usage/pipeline implementation, leaving the
existing facade to validate and run a pass. Keep profile validation, middleware order,
streaming/nonstreaming usage accounting, verification repair, and best-effort trace export
unchanged. Do not create a provider/profile plugin framework or new public agent interfaces.
Reach: `AgentFactory`, reasoning/triage/edit/verifier callers, `AgentLoopTests.cs`,
`AgentSessionHistoryTests.cs`, `TokenUsageDiagnosticTests.cs`, `VerificationAgentTests.cs`,
and Resolve/trace boundary tests.

### 7. FileAgentTraceWriter — isolate encoding from storage policy

[FileAgentTraceWriter.cs:179](../../src/ReviewForge.Infrastructure/Filesystem/FileAgentTraceWriter.cs#L179)
handles bounded encoding and Markdown rendering, while
[ReadLatestAsync:106](../../src/ReviewForge.Infrastructure/Filesystem/FileAgentTraceWriter.cs#L106)
and [Scan:284](../../src/ReviewForge.Infrastructure/Filesystem/FileAgentTraceWriter.cs#L284)
handle validated reads, retention, quota, permissions, and publication in the same 442-line file.

Extract a concrete bounded trace codec first; consider a storage-housekeeping component
only if the remaining class still mixes substantial concerns. Keep one facade-owned gate
covering reads, retention, quota admission, and writes. Preserve validation-before-deletion,
private permissions, no-overwrite publication, partial-pair behavior, budgets, and safe Markdown.
Reach: startup/DI, trace endpoint, `FileAgentTraceWriterTests.cs`, `AgentTraceOptionsTests.cs`,
`AgentTraceEndpointTests.cs`, and lifecycle tests. Trace failures must remain independent
of execution completion; this is not permission to redesign trace storage.

### 8. CheckoutEvictionExecutor — split phases, not the existing policy layer

[CheckoutEvictionExecutor.Evict:96](../../src/ReviewForge.Core/Workspaces/CheckoutEvictionExecutor.cs#L96)
spans 196 lines of a 292-line file. It mixes private cleanup, per-repository pooled cleanup,
survivor accounting, and global-budget eviction. `CheckoutEvictionPolicy`, lease storage,
and size caching are already separate components.

Start with named private methods for those three passes and one invocation-local report
accumulator. Reuse the existing policy/lease/cache components; add another class only if
one pass has enough independent behavior to justify it. Preserve age-plus-free-lease guards,
private cleanup without a pooled root, deletion-failure survivor handling, cross-repository
LRU, and counts/bytes. Reach: `RepoCheckoutPool`, `CheckoutEvictionWorker`,
`RepoCheckoutPoolTests.cs`, and `CheckoutEvictionWorkerTests.cs`.

### 9. VerifyFindingsStage — separate evidence preparation and verdict application

[VerifyFindingsStage.VerifyAsync:70](../../src/ReviewForge.Core/Pipeline/Stages/VerifyFindingsStage.cs#L70)
spans 142 lines of a 270-line file. It mixes candidate policy, guarded context reads, prompt
submission, provider execution, ordinary/draft failure policy, observation recording,
likelihood telemetry, and accepted-finding rewriting.

Extract evidence preparation and verdict application as focused internal operations. Keep
stage sequencing and strict-draft versus ordinary fail-open handling visible in the stage.
Reuse `FindingsVerifierPrompt` and `VerdictParser`; no new generic verification framework.
Reach: `StageCatalog`, `PipelineTests/VerifyFindingsStageTests.cs`,
`VerificationAgentTests.cs`, and observation tests. Preserve deterministic/trivial skips,
unavailable evidence, explicit abstention, missing/malformed verdicts, suggestion removal,
host cancellation, and observation evidence even when verification fails.

### 10. RunDetail — untangle publication state from page lifecycle

[RunDetail.razor.cs:9](../../src/ReviewForge.Service/Components/Pages/RunDetail.razor.cs#L9)
has 355 lines plus its Razor view. Route generation, refresh/disposal, decision drafts,
batch writes, history, publication confirmation, unknown outcomes, and reconciliation
all interact through page fields and busy flags.

Extract a run-local publication state component for frozen confirmation, unknown IDs, and
publication/reconciliation results. Reuse `FindingWorkspaceState` for decision drafts and
pure result reconciliation rather than create a competing workspace model. Keep route
cancellation, generation checks, refresh scheduling, and authentication handling at the page
boundary. Do not merely add more partial page files or introduce a global view-model framework.
Reach: `RunDetail.razor`, existing dashboard state/components, and `RunDetailPageTests.cs`.
Preserve late-response rejection, unsaved edits, no automatic retries, reconciliation
chunk fairness, focus return, navigation warnings, and session-expiry behavior.

## Selective backlog, not a reason for a sweeping rewrite

- **SqliteFindingStore:** the main file is 528 lines; its existing eight partial files total
  1,200. Splitting more partial files would not reduce responsibilities. The clearest
  local extractions are [GetRunSummariesAsync:31](../../src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.cs#L31)
  into a concrete summary query and [PruneAsync:454](../../src/ReviewForge.Infrastructure/Persistence/SqliteFindingStore.cs#L454)
  with its CTE into retention execution. Keep the existing ports/facade and transaction
  boundaries. Preserve publication-intent/observation atomicity, run upsert/backfills,
  latest-success retention, and pending/unreplied Resolve evidence. Use store, history,
  summary-ordering, decision, and push-intent tests. A full persistence decomposition needs
  a separate design pass through every partial implementation; it is not first-wave scope.
- **Endpoints:** [MapReviewForgeEndpoints:27](../../src/ReviewForge.Service/Api/Endpoints.cs#L27)
  spans 150 lines, mostly route metadata. Group registration/handlers by submission,
  draft decisions/publication, and diagnostics with a few named registration methods or
  concrete route modules. Preserve route names, status mappings, rate limits, group filters,
  session metadata, antiforgery, and the separate API-key-only MCP branch. This is lower-value
  navigation cleanup, not a reason for an endpoint-per-class framework.
- **DiffIndex:** [Parse:32](../../src/ReviewForge.Core/Analysis/DiffIndex.cs#L32) spans 148
  lines, but it is one cohesive parser state machine. Consider private section/hunk handlers
  or a private per-parse state object after higher-value work. Reuse `DiffPathParser`; keep
  malformed paths, truncation, binary/rename sections, and hunk-header precedence unchanged.
- **Not first-wave targets:** `AdoPullRequestSource` and `LibGit2SharpGitOps` are large but
  mostly adapter operations already grouped behind existing ports. Reorganizing them now
  offers less leverage than the mixed workflows above and adds vendor/live-host risk.
  Leave the newly split discovery components alone unless a concrete new need emerges.

## Draft route to the goal

1. **Agree on the first slice and verification permission.** Recommend publication first,
   then worker execution and draft operations. Record their existing behavioral invariants
   and run the relevant baseline suites only when authorized. Missing coverage becomes a
   characterization test before extraction, not an assumption that the suite protects it.
2. **Finish one subsystem at a time.** Extract pure decisions first where possible, then
   move side-effect owners intact. Add focused tests for the extracted responsibility and
   retain facade-level failure/concurrency tests. Update construction sites, DI, and fixtures
   in the same coherent slice; no temporary compatibility constructors or unused wrappers.
3. **Take a second wave only where it pays back.** Address shared repository search and
   editor session mechanics, then agent construction and trace encoding. Workspace/verifier/UI
   work can follow independently. Do not treat this inventory as authorization to change all
   candidates in one PR.
4. **Review and verify each slice.** Once authorized, run affected project tests with their
   coverage gate, then the full build/suite and architecture tests. Use the existing CI
   Windows/Linux matrix for filesystem-sensitive work. Run dashboard JavaScript and browser
   checks when that surface changes; scripted tests do not establish browser or live-ADO behavior.
5. **Stop when responsibilities are clear.** A coordinator should expose named phases and
   each extracted component should own real behavior/state. No hard method/file line limit,
   extra interfaces, new options, schema changes, package additions, generic workflow engine,
   or public API changes. Small behavior-preserving Conventional Commits; publication/push
   semantics changes belong in a separate explicitly scoped change.

### Completion criteria for an implementation slice

- Existing facade and client contracts remain unchanged; ordinary review, draft, and Resolve
  remain distinct. All in-scope callers, registrations, fixtures, and tests are migrated.
- Ownership, cancellation, transaction, audit, and recovery ordering are explicit and covered
  at the facade boundary, including partial failures. No new fallback behavior.
- Tests exercise component/facade behavior rather than fossilized private implementation.
  Existing production-code project coverage gates remain at least 95%; no coverage exclusions
  or assertion-free tests are added to make the refactoring pass.
- Assembly direction remains Core → ports and Infrastructure/Service → Core. Any deliberate
  dependency-direction change includes the corresponding architecture-test change.
- Verification results are fresh for that slice, with unrun cross-platform/browser/live-host
  checks stated separately. This analysis supplies no evidence that the branch builds or tests pass.

## Contracts to carry into implementation

Read [development](../development.md), [reviews](../reviews.md),
[resolution](../resolution.md), [API](../api.md),
[dashboard authentication and antiforgery](../dashboard.md#api-and-antiforgery-reference),
and [SQLite migrations](../database-migrations.md) for the affected slice.
The mandatory constraints remain in [AGENTS.md](../../AGENTS.md).

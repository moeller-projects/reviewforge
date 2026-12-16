# Draft implementation: local agent execution traces

Status: approved for implementation by the user's follow-up request. See
[implementation ledger](local-agent-trace-progress.md) for implementation state, rulings,
and verification gaps. This plan is not evidence that tests passed.

## 1. Goal and delivery boundary

Let an operator inspect an agent pass as local files: input, assistant text, provider-exposed reasoning summaries, tool calls/arguments, and tool results.

**Recommended first version: export session history when each agent pass ends**, successfully or exceptionally. This uses the history ReviewForge already retains rather than adding a second execution recorder. It produces a readable post-run session log, not a live debugger.

Included:

- Ordinary and draft review reasoning.
- Independent finding verification, including its format-repair turn in the same session.
- Each Resolve triage batch and each Resolve edit pass.
- Local JSON and Markdown artifacts, disabled by default.
- Best-effort partial history on failure/cancellation, explicit coverage labels, safe projection, bounded storage, and retention.

Excluded:

- Hidden chain-of-thought; only readable content actually returned by the provider is available.
- Live tailing, crash-proof capture, exact per-call prompts, physical retries, tool timing, or tracing every infrastructure operation.
- Session resumption, raw serialized SDK sessions, remote conversation storage, database changes, REST/MCP downloads, dashboard UI, and public file hosting.
- Direct chat calls outside `NativeReviewAgent`, including tool-free finding/discussion comparison. These do not have an agent session; label scope accordingly rather than implying whole-run coverage.

A hard process termination before export can leave no trace. This is an accepted v1 limitation, not something session serialization solves.

## 2. Approval and policy gates

Risk tier: **High**, because trace content includes private source code, prompts, comments, and edit payloads.

Before implementation, obtain approval for this specific exception to the current no-transcript policy. Drafting this plan is not that approval.

Required contract edits, delivered with the implementation:

1. Replace the blanket prohibition in `AGENTS.md` rule 9 with a narrowly scoped, explicitly enabled, local-file trace exception.
2. Preserve the independent `IRunExecutionStore` completion-marker rule verbatim in substance. Trace existence, success, expiry, and corruption never establish completion or authorize replay.
3. Revise `docs/model-profiling.md` to distinguish new local agent traces from retired detailed profiling. Do not revive the legacy metadata collector or UI.
4. Add the new configuration section to `docs/configuration.md`; keep `SessionTranscripts.*` retired. Do not silently restore that old option namespace.
5. Document an explicit diagnostic-write policy: trace failures warn and disable that export, without altering the agent result, cancellation, verification policy, Resolve edits, or push/recovery behavior. This is a narrow approved diagnostic exception, not an engine/provider fallback.

## 3. Evidence and existing seams

- `Directory.Packages.props` pins `Microsoft.Agents.AI` 1.29.0.
- `NativeReviewAgent.BuildAgent` already uses `InMemoryChatHistoryProvider` and per-service-call persistence.
- `RunCoreAsync` owns creation and use of the session, including verification format repair. Export belongs here, once per pass, after the last attempted turn.
- `AgentSessionHistoryTests` already characterize retained tool exchanges, partial history after later failure/cancellation, synthetic task-done responses, compaction, and concurrent session isolation.
- Those tests also show that history can contain `TextReasoningContent.ProtectedData`. Raw session serialization is therefore **not** an acceptable operator-facing export.
- Compaction reduces loaded model context, not archival session history. A trace must never claim to be the exact request sent to every physical model call.
- `ReviewContext.RunId` is available at stage callers but not currently present in `AgentRunRequest`.

Sources: [NativeReviewAgent](../../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs), [session history tests](../../tests/ReviewForge.Core.Tests/AgentSessionHistoryTests.cs), [review contract](../reviews.md), [Resolve contract](../resolution.md), and the [supplied Microsoft storage documentation](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/storage).

## 4. Proposed configuration

New Service-owned typed options: `AgentTraceOptions`, section `AgentTrace`.

| Key | Proposed default | Validation / meaning |
|---|---|---|
| `Enabled` | `false` | No capture work or trace-directory access while disabled |
| `Directory` | unset | Required absolute dedicated directory when enabled |
| `MaxPassBytes` | 8 MiB | 64 KiB–64 MiB; combined JSON and Markdown limit per pass |
| `MaxTotalBytes` | 256 MiB | At least `MaxPassBytes`, at most 10 GiB; managed trace-directory budget |
| `RetentionDays` | 3 | 1–30 days |

These are proposed defaults, not current settings. No content-category toggles, provider switches, configurable templates, or unbounded mode.

Example private configuration:

```toml
[AgentTrace]
Enabled = true
Directory = "/var/reviewforge/agent-traces"
```

Windows operators choose a dedicated absolute path with a private ACL. Startup validates an enabled directory's writability and containment restrictions. Runtime storage failures remain diagnostic failures under the explicitly approved policy above.

Do not put the directory beneath a checkout, static web root, repository source tree, or temporary pooled workspace. Docker can use a dedicated directory within the existing writable data volume; preserve read-only rootfs and non-root uid 1654. No new mount is necessary if that volume is used.

## 5. Artifact format and identity

Layout:

```text
<AgentTrace.Directory>/
  <runId:N>/
    <passId:N>.json
    <passId:N>.md
```

Generate `passId` freshly for every `RunCoreAsync` invocation. Reclaimed attempts sharing a run ID never overwrite earlier passes. Batch and fix ordering is represented by pass start timestamps; no mutable global pass counter or ambient current-run state.

Both files describe the same versioned projection. The JSON is authoritative; Markdown is a convenience view. Neither is a resumable Agent Framework session.

Top-level JSON fields:

- `schemaVersion`: 1.
- `runId`, `passId`, `runKind`, `stage`, `profile`.
- `startedAtUtc`, `endedAtUtc`.
- `outcome`: `returned`, `failed`, or `cancelled`; returned is not proof of accepted findings, completed task, committed edits, or successful PR publication.
- `historyCoverage`: `retained-session-history`.
- `truncated`, `omittedContentCount`, and `redactionsApplied`.
- `messages`: ordered roles and projected content parts.

Each content part has an explicit supported kind:

| Kind | Export |
|---|---|
| Text | Bounded, sanitized text |
| Reasoning summary | `TextReasoningContent.Text`, clearly labeled provider-exposed summary |
| Tool call | Call ID, tool name, bounded sanitized JSON arguments |
| Tool result | Call ID and bounded safe result projection |
| Unsupported content | Type/category marker only; no raw payload |

Exclude `ProtectedData`, `RawRepresentation`, arbitrary additional-property bags, credentials, authentication headers, provider continuation state, binary content, and arbitrary object serialization. Do not call `ToString()` on unsupported objects. Tool values require an explicit safe projection of the shapes produced by registered tools; characterize those shapes before deciding the exact supported scalar/object traversal.

Do not invent per-message timestamps: the retained messages do not establish when a tool executed. Preserve message order and call/result correlation; show unmatched calls as result unavailable, not failed or successful.

System instructions may live in chat options rather than message history. V1 exports session messages, not a separately captured instruction block. Markdown states this explicitly.

Markdown displays a short metadata/coverage header followed by role headings and content blocks. Tool calls/results use readable JSON or text blocks. Escape untrusted headings and choose code fences longer than any fence in content so repository text cannot break the document structure. No raw HTML generation or external resources.

## 6. Implementation design

### 6.1 Core domain and port

Proposed new files:

- `src/ReviewForge.Core/Reasoning/AgentTrace.cs`: immutable correlation, trace document, message/content projection records, closed outcome values.
- `src/ReviewForge.Core/Reasoning/AgentTraceProjection.cs`: allowlisted conversion, redaction, bounded traversal/content selection; no filesystem access.
- `src/ReviewForge.Core/Ports/IAgentTraceWriter.cs`: one asynchronous write operation receiving a projected document and cancellation token. No read, query, resume, or store lifecycle API.

Inject an optional writer into `NativeReviewAgent`, defaulting to absent for existing callers. Add optional trace correlation to the end of `AgentRunRequest` and to verification/triage/edit convenience-method parameters. Service calls always supply it; direct test/library calls without correlation do not export. Do not synthesize a misleading run ID.

Prefer a small correlation record containing run ID, run kind, and a closed stage identifier. Generate pass ID inside `RunCoreAsync`. Do not include PR titles, branch names, repository paths, or arbitrary stage text in filenames.

### 6.2 Agent export lifecycle

Keep the current history provider, function invocation decorators, compaction, retries, tool schemas, and provider options unchanged.

In `RunCoreAsync`:

1. Validate inputs and create the agent/session exactly as today.
2. If a writer and correlation are present, capture the pass identity and start time.
3. Run the existing logic, including the verifier repair request, inside a try/catch/finally lifecycle that records only the closed pass outcome.
4. Rethrow original failures without wrapping or replacing them. Do not convert a cancellation into success or a second agent run.
5. In `finally`, obtain retained messages through `InMemoryChatHistoryProvider.GetMessages(session)`, project them, and await one export. Do not clone the full conversation before applying bounds.
6. Use a fresh, short export deadline (proposed five seconds) instead of the cancelled run token. No detached writes, background tasks, or shutdown-blocking unbounded flush.
7. On an expected projection/IO/timeout failure, emit a bounded warning with generated correlation IDs and a closed error category only. Do not log exception messages, content, arguments, or full paths. Preserve the original outcome.

Projection and writing share the same bounded export budget. Do not promise hard deadlines for blocking filesystem syscalls; size/traversal limits and cooperative cancellation bound application work, not an unhealthy operating system.

If validation, agent construction, or session creation fails before a session exists, there is no session export. Existing run diagnostics remain responsible for those failures.

`CreateAgent` remains a low-level public test seam: callers directly running its returned agent are not automatically traced. Only the Service's owned `RunCoreAsync` lifecycle exports.

### 6.3 Caller plumbing

Update these production callers with explicit correlation:

| File | Correlation / behavior |
|---|---|
| `Pipeline/Stages/ExecuteReasoningStage.cs` | Run ID/kind and execute-reasoning stage |
| `Pipeline/Stages/VerifyFindingsStage.cs` | Same run, verify-findings stage; initial and repair turns share one pass |
| `Resolve/Stages/TriageCommentsStage.cs` | Same run, triage-comments stage; one fresh pass ID per batch |
| `Resolve/Stages/ApplyFixesStage.cs` | Same run, apply-fixes stage; one fresh pass ID per fix pass |

Gate-skipped/trivial/no-candidate paths that never invoke the agent create no trace. Multiple passes under a run are not separate `ReviewRun` records.

### 6.4 Infrastructure writer and retention

Proposed files:

- `src/ReviewForge.Infrastructure/Filesystem/FileAgentTraceWriter.cs`.
- `src/ReviewForge.Infrastructure/Filesystem/AgentTraceMarkdown.cs` for rendering only if separating it makes the writer clearer; otherwise keep rendering private in the writer.

Responsibilities:

- Create only generated run/pass paths beneath the configured dedicated root. Reject linked/reparse-point destinations; do not follow links during cleanup. Shared untrusted writable directories are unsupported.
- Use restrictive Unix modes (directories 0700, files 0600) at creation. On Windows require/document a restricted parent ACL and retain its inheritance; permission behavior needs platform-specific validation.
- Bound projection traversal depth, string length, message count, and output bytes. Check UTF-8 encoded size including JSON escaping and Markdown overhead, not character count. Never emit invalid truncated JSON or split Unicode sequences.
- When the budget is reached, retain a chronological prefix and explicit truncation metadata. Reserve metadata/footer space. Do not create two independently inconsistent content projections.
- Write unique temporary files in the destination directory, then rename each completed file. Readers ignore temporary files. The pair is not an atomic transaction: JSON may survive without Markdown if the second write fails, which is an explicitly acceptable diagnostic state.
- Serialize housekeeping and export admission inside the singleton writer. Reserve space for both files before publishing. Evict oldest completed pass artifacts to meet the byte budget; delete expired artifacts during enabled startup and each export. Retention is opportunistic, not a precise deletion deadline while the Service is idle.
- Clean stale temporary files during startup. Bound cleanup work per export and refuse a new export with a safe warning if capacity cannot be reclaimed; never make cleanup an unbounded stage delay.
- Retain only trace-owned generated files; do not recursively delete arbitrary directory contents. Unknown files consume the directory budget but are not deletion candidates. The directory must be dedicated and single-Service-owned.

No background retention worker in v1. No trace deletion participates in queue acknowledgment, finding retention, or Resolve push-intent recovery.

### 6.5 Service wiring

- Add `Configuration/AgentTraceOptions.cs`, DataAnnotations plus cross-field/path validation using existing options patterns.
- Register options through `Hosting/ServiceCollectionExtensions.Options.cs`.
- Register the file writer only when enabled in the adapter registration layer; no filesystem initialization while disabled.
- Use enabled startup validation/housekeeping with the existing hosted startup conventions; inspect ordering before selecting an existing hook or a small dedicated startup service.
- Pass the optional writer from `Pipelines/AgentFactory.cs` to `NativeReviewAgent` without requiring a fake/no-op writer in the disabled case.
- Add reusable fakes under `ReviewForge.Testing`, with narrow throw/delay knobs rather than duplicate throwing subclasses.

## 7. Privacy and presentation rules

1. Redact obvious credential forms and sensitive JSON property names before file creation. Bound regex/traversal work; do not duplicate arbitrary unbounded diagnostic serialization.
2. Explicitly exclude opaque reasoning/protected data and raw SDK state. A fixture containing these values must never leak them into either file or logs.
3. Source and natural-language content cannot be reliably secret-scrubbed. State that files remain sensitive even after redaction; opting in authorizes local retention of otherwise allowed prompt/tool content.
4. Do not change repo deny patterns or grant the agent access to the trace directory. The host writes traces; agents receive no new tools.
5. Add ignores for the documented repository-local development trace directory, if offered, and exclude it from the Docker context. Prefer paths outside the source tree. Ignore rules cannot protect arbitrary operator-chosen paths.
6. Never attach these artifacts automatically to PR comments, diagnostics API responses, logs, or telemetry.

## 8. Acceptance criteria

- **Disabled:** GIVEN tracing is disabled, WHEN any run executes, THEN no projection runs and no trace directory is inspected or created.
- **Basic trace:** GIVEN an enabled scripted review with ReadFile and TaskDone, WHEN the agent returns, THEN JSON and Markdown show each retained message/exchange once, preserve call IDs, and distinguish synthetic task-done text from physical-call evidence.
- **Reasoning:** GIVEN synthetic readable reasoning with protected data, WHEN exported, THEN the readable summary is labeled and protected data is absent from both files and logs.
- **Failure/cancellation:** GIVEN an earlier successful exchange and a later failure/cancellation, WHEN the pass unwinds, THEN available history is exported with the appropriate outcome, missing results are not invented, and the original exception/cancellation is unchanged.
- **Verifier repair:** GIVEN malformed first verifier output, WHEN repair occurs, THEN both turns appear in one pass artifact; ordinary-review fail-open and draft strictness remain unchanged.
- **Isolation:** GIVEN concurrent sessions or repeated Resolve batches/fix passes, WHEN exported, THEN no content crosses pass boundaries and no previous file is overwritten.
- **Compaction:** GIVEN compacted model input, WHEN exported, THEN retained archival messages remain eligible for export within limits and coverage never claims exact per-call context.
- **Bounds:** GIVEN oversized/deep/untrusted content, WHEN exported, THEN both files remain valid and within combined limits, with explicit omission/truncation labels.
- **Storage failure:** GIVEN full disk, access denial, rename failure, or export timeout, WHEN export is attempted, THEN the review result/exception and durable execution completion remain unchanged; warning content is safe.
- **Lifecycle:** GIVEN expired/completed artifacts and a near-full budget, WHEN startup/export runs, THEN only eligible trace-owned files are removed; unknown files, active temp files, symlinks, and external targets are not followed/deleted.
- **No behavior expansion:** GIVEN trace artifacts exist or are deleted, WHEN queue recovery or Resolve recovery executes, THEN neither uses them as completion or push evidence.

## 9. Ordered implementation tasks

Estimates are rough engineering sizes: S = hours; M = roughly a day; L = several days. No estimate is a commitment.

| ID | Deliverable | Estimate / reliability | Depends on | Done when |
|---|---|---|---|---|
| T01 | Approve local-content retention, snapshot-only scope, diagnostic failure policy; update contracts | S / high | User approval | AGENTS/config/profiling contracts agree; independent completion rule remains intact |
| T02 | Characterize safe projection inputs with existing scripted agents | 2-hour timebox | T01 | Tests enumerate real registered-tool result shapes, synthetic reasoning, unsupported objects, and installed history read semantics; remaining unknowns are recorded |
| T03 | Deliver disabled-by-default review export end-to-end | M / low | T02 | Core port/projection, writer, options/DI, main review caller, JSON/Markdown and disabled-path tests work together; no new dependencies |
| T04 | Extend to verification and Resolve passes, including exceptional exits | M / medium | T03 | Every listed Service agent entry path is correlated; repair/partial history/concurrency tests pass without changing execution semantics |
| T05 | Harden local storage and exercise limits/privacy | L / low | T03; T04 before final verification | Permissions, safe filenames, symlink handling, byte budgets, truncation, retention, temp-file and write-failure tests pass on supported platforms |
| T06 | Complete operator docs and whole-change verification | M / medium | T04, T05 | Docs cover opt-in, sensitive content, exclusions and cleanup; authorized build/tests/coverage succeed or exact gaps are reported |

Hard dependency graph: T01 → T02 → T03 → T04 → T06, and T03 → T05 → T06. T04 and most T05 work can be developed independently; final failure-path assertions must cover their combination.

Likely critical path: T01 → T02 → T03 → T05 → T06. No production enablement before T05/T06.

Write behavioral tests before implementation in each slice. Do not retain unused abstraction or production code merely to preserve coverage.

## 10. Verification plan

Core tests:

- Extend `AgentSessionHistoryTests` only for missing characterization; reuse existing evidence rather than copying all tests.
- Add `AgentTraceTests` for safe projection, omission/redaction, role/content ordering, export lifecycle, original exceptions, cancellation, and pass isolation.
- Extend verifier and Resolve boundary tests for caller correlation and multi-pass behavior.

Infrastructure tests:

- Real temporary directories for JSON/Markdown output, encoding, byte boundaries, permissions where supported, retention, immutable filenames, and orphan temporary files.
- Deterministic failure seams for disk/write/rename/timeouts; prefer narrow internal hooks only when real filesystem setup cannot reliably produce the condition.
- Symlink tests on capable runners and explicit platform coverage gaps when privileges prevent creation; do not present skipped tests as evidence.

Service/architecture tests:

- Host configuration validation, disabled no-IO behavior, enabled wiring, safe warnings, and startup housekeeping.
- Trace-export failure cannot prevent independent completion or queue acknowledgment; trace deletion cannot permit replay.
- Confirm Core stays free of filesystem adapters. Update architecture assertions only if their existing contracts need an explicit new port; do not weaken boundary rules.
- Preserve ≥95% line coverage separately for Core, Infrastructure, and Service test projects. Architecture tests remain the documented exception.

After explicit authorization, run targeted suites during development, then `dotnet build` and `dotnet test` for final proof. No live provider is required for baseline coverage. Any claim about real OpenAI/Codex reasoning-summary availability requires a separate authorized live check; synthetic history tests prove only retention/projection.

## 11. Decisions and unknowns before implementation

| Item | Proposed resolution | Owner / deadline |
|---|---|---|
| Snapshot vs live log | Snapshot after each pass; hard-crash loss accepted | User / before T01 |
| Retain sensitive prompt/tool text | Explicit opt-in; redaction is not a confidentiality guarantee | User / before T01 |
| Failure policy | Best-effort export, safe warning, never modify execution outcome | User / before T01 |
| Windows ACL expectations | Dedicated operator-restricted directory; validate supported deployment procedure | Implementer/operator / before T05 completion |
| Exact tool result shapes and safe serializable subset | Inspect installed types and characterize registered tools; unsupported values become markers | Implementer / T02 |
| Default byte/retention budgets | 8 MiB/pass, 256 MiB total, 3 days; confirm operational suitability | User/operator / before enablement |

If live tailing or hard-crash evidence is mandatory, stop and revise this design before coding. That is a different scope: incremental event capture at model/tool boundaries, rather than a session-history export.

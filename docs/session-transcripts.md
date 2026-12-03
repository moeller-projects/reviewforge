# Session transcripts

Session transcripts show framework-observed agent conversations, including read-only finding verification, finding-to-thread comparison, and historical direct finding-verifier exchanges after a run ends: user and assistant messages, tool requests/results, and readable provider-exposed reasoning when supplied. They replace detailed call profiling for new runs; they are not a physical request audit or a resumable checkpoint.
Terminal dashboard checks and prepublication comparisons append independent sessions without replacing the original
review transcript, extending its expiry, or changing execution completion markers. Disabled or expired capture is not
resurrected. No diagnostic transcript is restored as model context.

## Capture policy

Content capture is **on by default**. It retains repository code, PR discussion, and source-bearing
tool results. Disable it on deployments that are not authorized to retain that content:

```text
SessionTranscripts__Enabled=false
```

For Docker Compose, set `SESSION_TRANSCRIPTS_ENABLED=false`. Restart the host after changing
configuration. Capture applies to new runs, not historical runs. Disabled capture is reported as
disabled, not as an empty conversation.

The SQLite volume and backups require deployment-managed protection. SQLite is not encrypted by this feature. Existing API-key and dashboard-session authentication controls reads; they do not introduce individual-user or repository-scoped permissions.

## Configuration

| Setting | Default | Range |
| --- | --- | --- |
| `SessionTranscripts:Enabled` | `true` | Boolean |
| `SessionTranscripts:RetentionDays` | 7 | 1–365 |
| `SessionTranscripts:MaxSessions` | 100 | 1–100 |
| `SessionTranscripts:MaxMessages` | 10,000 | 1–10,000 |
| `SessionTranscripts:MaxRunBytes` | 10 MiB | 1 KiB–10 MiB |
| `SessionTranscripts:MaxContentBytes` | 512 KiB | 1 byte–512 KiB |
| `SessionTranscripts:CleanupBatchSize` | 10 runs | 1–1,000 |
| `SessionTranscripts:CleanupIntervalMinutes` | 60 | 1–1,440 |

Ordered rows represent individual content blocks; the message limit conservatively counts those rows. Limits apply across the run, not separately per agent pass. Each page carries the complete bounded session directory, including empty/failed sessions. Capture beyond the session cap is explicitly truncated. Projection limits do not bound the framework's retained in-memory conversation history.

## Read a transcript

Authenticated API clients can request pages using:

```text
GET /reviews/{runId}/transcript?after=0&count=50
```

`after` is the last sequence from the previous page; `count` accepts 1–100. Follow `nextSequence` until it is absent. A page can contain fewer rows than requested because serialized responses are limited to 2 MiB. Page counts are not whole-run totals.

Queued/running runs expose no transcript content. Skipped runs do not retain it. Historical runs cannot be backfilled from old metadata profiles. Reads distinguish disabled capture, no agent session, empty history, partial history, truncation, expiry, and unavailable legacy content.

To download the bounded transcript as JSON, request:

```text
GET /reviews/{runId}/transcript/download
```

The export is streamed as `{"pages":[TranscriptPage,...]}` using the same authorization, terminal-only gate, expiry checks and projection as paged reads. It is diagnostic data, never a session import format.

Included sessions cover the main Review/ReviewDraft pass, author-commanded fixes, Resolve triage batches, Resolve bounded fixes, and read-only `VerifyFindings` agent sessions. Session identities keep each profile and pass separate. The verifier uses one independent `Verification` / `main` session, including repository tool exchanges and an optional JSON-format repair in the same history and budgets. A failed or cancelled session retains framework-observed history as incomplete, without exception text. Older transcripts may contain the previous tool-free verifier's direct `main` and `json-retry` exchanges; they cannot be backfilled with agent investigation.

## What the content means

- A tool-call row records a request observed in the conversation. It does not prove the tool ran or its external side effects succeeded.
- A tool-result row records the result retained by the framework. A failed/cancelled invocation can omit pending results or in-flight output.
- Readable reasoning is provider-exposed content, **not private chain of thought**. Missing reasoning remains unavailable; no model is called to reconstruct it.
- Protected/encrypted reasoning state, raw SDK objects, arbitrary additional properties, credentials/headers, and exception text are excluded by the typed projection. Unsupported content is identified rather than serialized generically.
- The application's task-done guard can produce a final synthetic message; its origin is identified rather than attributed to the provider.
- New verifier messages have origin `framework-history`, including repository tool calls/results. Historical tool-free verifier messages retain `direct-chat-exchange` origin. Instructions supplied through chat options remain excluded.
- Candidates skipped for unavailable code context or prompt budget are not claim-only verifier requests. A preflight-aborted strict draft or an all-skipped ordinary review has no verifier session. A returned `insufficient-context` verdict is still a captured response, with the finding visibly unverified; capture does not turn abstention into confirmation.
- Stage inspectors and transcript sessions show provider-reported input, output, and total tokens. Session usage covers the whole attempt, not just the current page or retained text. Missing usage is unavailable, not zero; failed attempts may have partial or unavailable usage.
- Compaction and history-provider behavior can affect what is retained. A successful run does not establish lossless capture of every request, retry, delta, or message.

Known credential patterns and secret-valued tool properties are redacted before durable storage. Redaction cannot guarantee that arbitrary source code contains no secrets. Keep capture restricted even after redaction.

## Storage and recovery

Transcript content has separate additive SQLite storage and retention. It is not added to normal status responses, metadata profile tables, ordinary logs, or telemetry. Expired content is denied at read time even before cleanup deletes it.

Execution-completion markers are independent of transcript capture and retention. Reclaimed completed executions are acknowledged without rerunning the review or publication, even when capture was disabled or content expired. Legacy finalized-profile markers remain recognized for recovery.

Transcript persistence is awaited before execution finalization. A write failure visibly fails the run; there is no fallback to logs, another engine, or an unprotected file. Failure finalization preserves the original error if storing diagnostic content also fails.

## Verification boundary

Restore, solution build, the full .NET suite with every ≥95% line-coverage gate, and JavaScript tests (using Bun's Node-compatible test support) pass locally. Executed characterization tests verify explicit per-call persistence, failure history, session isolation and compaction of model input without pruning archival history. Compaction is explicitly registered inside the custom client pipeline because `UseProvidedChatClientAsIs` disables automatic decorators.

Real-browser visual/focus behavior and live-provider reasoning availability remain unverified. SDK support and synthetic reasoning fixtures do not prove that a configured live model emits readable reasoning.

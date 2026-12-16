# Investigation: local, viewable agent session files

## Question and decision

Can ReviewForge use Microsoft Agent Framework session storage to produce local files showing an agent's conversation and tool activity?

**Yes, technically.** A serialized session is a state snapshot, however, not a live execution log. Adding either transcript storage or session snapshots containing conversations would require changing ReviewForge's explicit no-transcript contract first. No implementation is included here.

## Findings

- The supplied Microsoft storage documentation supports serializing the complete C# session with `agent.SerializeSession(session)` and restoring it with `DeserializeSessionAsync`. In-memory history is accessible through `InMemoryChatHistoryProvider.GetMessages(session)`. This supports a local JSON snapshot plus a separate readable rendering; serialization alone does not provide a session-log viewer. [Microsoft storage documentation](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/storage), supplied by the user.
- ReviewForge already configures `InMemoryChatHistoryProvider`, per-service-call history persistence, and history-provider conflict checks. `RunCoreAsync` creates a fresh session and currently does not export it. This is the existing integration seam, rather than a need for a new external storage system. [NativeReviewAgent.cs](../../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs), `BuildAgent`, `CreatePipeline`, and `RunCoreAsync`.
- The current pipeline explicitly compacts loaded requests rather than archival history. An exported session and the exact context sent to each model call are therefore different artifacts. [NativeReviewAgent.cs](../../src/ReviewForge.Core/Reasoning/NativeReviewAgent.cs), `CreatePipeline`.
- The supplied history-provider lifecycle stores new request and response messages and avoids duplicating loaded history. Its default invoked handler skips failed invocations. A final snapshot therefore must not be presented as a complete crash/failure audit. Exact tool-call/result serialization and partial-failure coverage should be tested against the installed package before implementation. [Microsoft storage documentation](https://learn.microsoft.com/en-us/agent-framework/concepts/agents/conversations/storage), supplied by the user; [package version](../../Directory.Packages.props): Microsoft.Agents.AI 1.29.0.
- ReviewForge explicitly prohibits new conversation transcripts and transcript stores. Its current diagnostics are not a transcript feature. [AGENTS.md](../../AGENTS.md), hard rule 9; [model-profiling.md](../model-profiling.md), current compatibility contract.

## Recommendation

If the contract is deliberately revised, start with an opt-in, local-only export of each agent pass, rendered as chronological assistant messages, tool calls/arguments, and tool results. A structured snapshot can support that renderer; a separate incremental event log is needed if live updates, call durations, retries, or failed-tool events are required. Keep any diagnostic writes independent of durable execution completion.

Call the output an **execution trace**, not a record of the model's private thoughts. Only reasoning summaries or explanations actually exposed by the provider can be displayed; session storage cannot reveal hidden chain-of-thought.

Treat the files as sensitive: messages, tool arguments, and tool results can contain repository source and private PR content. Use restricted permissions, bounded size/retention, and keep exports out of Git and public web roots.

## Verification limits

This investigation used the user-supplied Microsoft documentation and current repository source. No live-provider calls, builds, serialization round trips, or failure-path experiments were run. The installed package's exact serialization coverage and any provider-exposed reasoning summaries remain unverified.

# Plan 04 — Replace the vendored Responses adapter with Microsoft.Extensions.AI.OpenAI

| | |
|---|---|
| Branch | `cleanup/04-upstream-responses` (standalone off `main`; must not block other cleanup) |
| Commit | `refactor(infra): use Microsoft.Extensions.AI.OpenAI Responses client` |
| Risk | medium: swaps the component that talks to the model |
| Size | ≈ −2,850 src, ≈ −1,500 test lines, +1 package |

## Goal

Delete the copy of Microsoft's OpenAI Responses `IChatClient` adapter in `src/ReviewForge.Infrastructure/Chat/`
and use the official `Microsoft.Extensions.AI.OpenAI` package instead. Behaviour, as observed through
`ChatClientFactory`, must not change.

## Why

- `ResponsesChatClientAdapter.cs` and its mappers still carry the .NET Foundation licence header. They are a fork of
  upstream code, roughly 2.85k lines.
- The adapter uses reflection to call `internal` `ResponsesClient` overloads, making it fragile across OpenAI SDK updates.
- `ChatClientFactory` uses custom `Transport`, `ClientRetryPolicy(0)` and
  `ChatOptions.RawRepresentationFactory` returning `CreateResponseOptions`. Upstream parity for the
  selected version must be demonstrated, especially the raw callback and Codex wire format.
- Background responses and continuation tokens have no production callers outside `Chat/`.
  They are upstream-version-dependent capabilities, not proven vendored-only features.
- It also resolves the three unused members from the old `cleanup-follow-ups.md` ("finding 4").

## Preconditions

- [ ] Re-read `Directory.Packages.props` at implementation time. The inspected baseline uses
      `Microsoft.Extensions.AI` 11.1.0 and `OpenAI` 2.15.0, not M.E.AI 11.0.1.
- [ ] Record the exact upstream package version and its NuGet dependency constraints. Confirm a
      compatible package graph; bump OpenAI only if required and prove the same behavioural contract.
      General upstream docs do not establish parity for the selected binary version.
- [ ] Timebox the compatibility investigation to half a day. Without authorized factory tests and
      provider smoke evidence, leave adoption gated. A blocker uses the fallback below and never
      holds up plans 05–09; this is a development choice, not a runtime provider fallback.

## Steps

### 1. Add the package

```diff
--- a/Directory.Packages.props
+++ b/Directory.Packages.props
     <PackageVersion Include="Microsoft.Extensions.AI" Version="11.1.0" />
+    <PackageVersion Include="Microsoft.Extensions.AI.OpenAI" Version="<chosen version>" />
--- a/src/ReviewForge.Infrastructure/ReviewForge.Infrastructure.csproj
+++ b/src/ReviewForge.Infrastructure/ReviewForge.Infrastructure.csproj
         <PackageReference Include="Microsoft.Extensions.AI"/>
+        <PackageReference Include="Microsoft.Extensions.AI.OpenAI"/>
```

```bash
dotnet restore ReviewForge.slnx --force-evaluate     # refresh every packages.lock.json
```

### 2. Switch the factory to the upstream extension

The upstream `AsIChatClient()` extension lives in namespace `Microsoft.Extensions.AI`. Delete the local
`OpenAIClientExtensions` first, or the two `AsIChatClient` methods become ambiguous.

```diff
--- a/src/ReviewForge.Infrastructure/Chat/ChatClientFactory.cs
+++ b/src/ReviewForge.Infrastructure/Chat/ChatClientFactory.cs
@@ private IChatClient CreateCodexClient()
         var authHttp = new HttpClient(transportHandler);

-        var client = new ResponsesChatClientAdapter(
-            new OpenAIClient(new ApiKeyCredential("unused"), new OpenAIClientOptions
-            {
-                Endpoint = new Uri(CodexEndpoint),
-                RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
-                Transport = new HttpClientPipelineTransport(authHttp),
-            }).GetResponsesClient());
+        var client = new OpenAIClient(new ApiKeyCredential("unused"), new OpenAIClientOptions
+            {
+                Endpoint = new Uri(CodexEndpoint),
+                RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
+                Transport = new HttpClientPipelineTransport(authHttp),
+            })
+            .GetResponsesClient()
+            .AsIChatClient();
@@ private IChatClient CreateOpenAiClient()
-        return new ChatClientBuilder(new ResponsesChatClientAdapter(
-            new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions).GetResponsesClient()))
+        return new ChatClientBuilder(
+                new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions).GetResponsesClient().AsIChatClient())
             .ConfigureOptions(options => ConfigureLocalHistory(options, streaming: false))
             .Build();
```

`ConfigureLocalHistory` stays exactly as it is. It sets `StoredOutputEnabled = false` and `StreamingEnabled`
on the raw `CreateResponseOptions`, and rejects `PreviousResponseId`/`ConversationOptions`.

If `AsIChatClient` needs the model id (some versions take `string? defaultModelId`), pass nothing. The agent sets
`ChatOptions.ModelId` per call. Verify with the factory tests in step 4.

### 3. Delete the vendored code

`src/ReviewForge.Infrastructure/Chat/`:

- [ ] `ResponsesChatClientAdapter.cs`
- [ ] `ResponsesRequestMapper.cs`
- [ ] `ResponsesResponseMapper.cs`
- [ ] `ResponsesStreamingMapper.cs`
- [ ] `ResponsesClientContinuationToken.cs`
- [ ] `OpenAIClientExtensions.cs`
- [ ] `OpenAIJsonContext.cs`
- [ ] `OpenAIRequestPolicies.cs`
- [ ] `RequestOptionsExtensions.cs`

Keep `ChatClientFactory.cs`, `ChatProviderOptions.cs`, the Codex files and every `DelegatingChatClient`
(retry, governor, task-done guard).

`tests/ReviewForge.Infrastructure.Tests/` (they test the vendored mappers directly):

- [ ] `OpenAIAdapterHelperTests.cs` (247)
- [ ] `OpenAIJsonContextCoverageTests.cs` (64)
- [ ] `ResponsesInputVariantsTests.cs` (171)
- [ ] `ResponsesOutputMappingTests.cs` (168)
- [ ] `ResponsesOutputVariantsTests.cs` (174)
- [ ] `ResponsesRequestMappingTests.cs` (218)
- [ ] `ResponsesStreamingVariantsTests.cs` (279)
- [ ] `ResponsesToolMappingTests.cs` (201)
- [ ] In `ChatProviderOptionsCoverageTests.cs`, delete only the two continuation-token tests and their
      `SerializedContinuationToken` helper/usings. Keep provider parsing and model-validation tests.
      Search the entire test tree for deleted adapter types, not only the listed mapper files.

### 4. Keep the behavioural suite green

`ChatClientFactoryTests.cs` drives the real factory against `StubHttpMessageHandler`, so it is the acceptance
suite for this PR. Do **not** delete these tests to make the build pass. Each one maps to a
property ReviewForge depends on:

| Test | Property |
|---|---|
| `Codex_request_disables_storage_and_enables_streaming` | `store=false`, `stream=true` reach the wire |
| `Codex_nonstreaming_entry_aggregates_underlying_provider_stream_usage` | usage (incl. cached input tokens) survives SSE aggregation |
| `Sdk_does_not_hide_transient_generation_retries_from_agent_budgets` | `ClientRetryPolicy(0)`: no hidden SDK retries |
| `Typed_provider_failure_status_does_not_require_profiling` | HTTP failures surface with a typed status |
| `Responses_request_preserves_multimodal_user_content` | content mapping |
| `Responses_streaming_maps_text_and_completed_function_calls` | tool calls round-trip with local history |
| `Responses_background_response_can_resume_streaming` | Unused production capability; version-dependent (see below) |

- [ ] `Responses_background_response_can_resume_streaming`: ReviewForge never sets
      `AllowBackgroundResponses` or uses continuation tokens. If the test fails against upstream, delete it and
      say so in the PR description. If it passes, keep it.
- [ ] Usage: `NativeReviewAgent` (lines ≈ 399 and 434) reads `UsageDetails.CachedInputTokenCount`. Add an assertion
      to the Codex usage test that `CachedInputTokenCount` is populated from
      `usage.input_tokens_details.cached_tokens`. If upstream doesn't populate it, map it in a small
      `DelegatingChatClient` from the raw response rather than re-vendoring.
- [ ] `CodexStreamingChatClientTests` (turning a non-streaming call into one SSE stream) must pass unchanged.

### 5. Smoke test against the real providers

Obtain separate authorization for provider calls and sandbox PR writes; never infer it from approval
of this plan or use production PRs as test fixtures.

- [ ] Codex: run one review on a small test PR with `Reasoning:Provider = "openai-codex"` and check that
      stage diagnostics still show their existing token aggregates. Cached-input mapping is proven
      by the factory usage test: current `TokenUsageDiagnostic` does not expose cached subcounts in
      the dashboard. Do not add a new diagnostic/accounting subsystem just to satisfy this smoke check.
- [ ] OpenAI API key path: same, with `Reasoning:Provider = "openai"` and `OPENAI_API_KEY`, if you use it.
- [ ] One resolve run, which exercises tool calls plus the edit loop.

## Verification

```bash
git grep -n "ResponsesChatClientAdapter\|ResponsesRequestMapper\|ResponsesResponseMapper\|ResponsesStreamingMapper\|OpenAIRequestPolicies\|OpenAIJsonContext\|PatchModelIfNotSet\|ToResponseTokenUsage" -- src tests   # → nothing
git grep -n "Licensed to the .NET Foundation" -- src   # → nothing
```

## Acceptance criteria

- [ ] All production-contract cases in `ChatClientFactoryTests`, `CodexStreamingChatClientTests`,
      `LlmGovernorTests` and `FindingComparisonTransportTests` pass. In the factory suite only the unused
      background-response case may be deleted; direct tests of removed vendor internals are retired
      as listed in step 3.
- [ ] Smoke reviews succeed with the same token-usage visibility as before.
- [ ] `packages.lock.json` files are updated and CI's `--locked-mode` restore passes.
- [ ] The Infrastructure coverage gate still passes at **95%** (decision 2026-12-10). Removing about 2.8k well-covered lines
      raises the weight of the uncovered remainder. If it dips, add meaningful tests in this PR, for example for
      `CodexAuthHandler` / `CodexStreamingChatClient` edge cases. Never add assertion-free tests.

## Fallback

If upstream lacks something essential (for example, a request-body difference Codex rejects), close this PR and
open a small one instead that only deletes the three unused members and their dedicated tests:
`PatchModelIfNotSet` (+ `PatchModelIfNotSet_*` tests), `OpenAIApiTypeChatCompletions`, and `ToResponseTokenUsage`
(+ `Response_usage_mapping_preserves_cache_and_reasoning_subcounts`). Record the blocker in the PR.

## PR description

> Replaces the vendored copy of the OpenAI Responses `IChatClient` adapter (≈2.85k lines, with reflection
> into internal SDK overloads) with the official `Microsoft.Extensions.AI.OpenAI` package. The factory-level
> behaviour suite preserves ReviewForge's wire, usage and retry contracts. List the chosen versions,
> actual test/smoke evidence and any unperformed provider check; do not pre-fill a green result.

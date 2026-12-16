using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Reasoning;

/// <summary>Composes the agent middleware without owning current-pass state.</summary>
internal static class NativeAgentPipeline
{
    public static IChatClient Create(IChatClientFactory factory, AgentOptions options, ReviewCollector collector,
        AgentTokenUsage usage, ChatTier tier, int maxToolRounds, ILogger? logger)
    {
        IChatClient observed = new UsageObservationChatClient(factory.Create(tier), usage);
        IChatClient guarded = new TaskDoneGuardChatClient(collector, observed);
        IChatClient retrying = new RetryingChatClient(guarded, factory.IsTransientFailure, logger);
        IChatClient invoking = new ChatClientBuilder(retrying)
            .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = maxToolRounds)
            .UsePerServiceCallChatHistoryPersistence()
            // UseProvidedChatClientAsIs disables automatic context decorators. Compact
            // each loaded request inside history persistence, not the archival history.
            .UseAIContextProviders(new CompactionProvider(new SlidingWindowCompactionStrategy(
                CompactionTriggers.TokensExceed(options.CompactionTokenThreshold))))
            .Build();
        return new UsageTrackingChatClient(invoking, usage, logger, options.DebugLogging);
    }

    // Observe real provider responses before tool-loop aggregation or synthetic task-done replies.
    private sealed class UsageObservationChatClient(IChatClient inner, AgentTokenUsage usage) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            usage.Observe(response.Usage);
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var reported = false;
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                foreach (var content in update.Contents.OfType<UsageContent>())
                {
                    reported = true;
                    usage.Observe(content.Details);
                }

                yield return update;
            }

            if (!reported) usage.Observe(null);
        }
    }

    private sealed class UsageTrackingChatClient(
        IChatClient inner,
        AgentTokenUsage usage,
        ILogger? logger = null,
        bool debugArgs = false) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            usage.Add(response.Usage);
            var model = options?.ModelId ?? "default";
            LlmTelemetry.LlmRequests.Add(1, new TagList {{"model", model}});
            var inputTokens = response.Usage?.InputTokenCount ?? 0;
            var outputTokens = response.Usage?.OutputTokenCount ?? 0;
            if (inputTokens > 0)
            {
                LlmTelemetry.LlmTokens.Add(inputTokens, new TagList {{"token_type", "input"}, {"model", model}});
            }

            if (outputTokens > 0)
            {
                LlmTelemetry.LlmTokens.Add(outputTokens, new TagList {{"token_type", "output"}, {"model", model}});
            }

            // Prompt-cache measurement: emitted only when the provider reports cached
            // input tokens — absence means "unsupported/unknown", never zero-spam.
            var cachedTokens = response.Usage?.CachedInputTokenCount ?? 0;
            if (cachedTokens > 0)
            {
                LlmTelemetry.LlmCachedTokens.Add(cachedTokens, new TagList {{"model", model}});
            }

            logger?.LogDebug(
                "llm call: iteration tokens in={InputTokens} out={OutputTokens} elapsed={ElapsedMs}ms toolCalls={ToolCallCount}",
                response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0,
                sw.ElapsedMilliseconds, response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count());
            if (debugArgs)
            {
                foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
                {
                    logger?.LogDebug("tool call {Tool} argsLength={ArgsLength}", call.Name,
                        call.Arguments is null ? 0 : JsonSerializer.Serialize(call.Arguments).Length);
                }
            }

            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                // Usage arrives as a UsageContent on the terminal streaming update; the
                // Codex provider is always streaming under the hood, so skipping this
                // would silently under-count tokens versus the GetResponseAsync path.
                foreach (var usageContent in update.Contents.OfType<UsageContent>())
                {
                    usage.Add(usageContent.Details);
                    var cachedTokens = usageContent.Details.CachedInputTokenCount ?? 0;
                    if (cachedTokens > 0)
                    {
                        LlmTelemetry.LlmCachedTokens.Add(
                            cachedTokens,
                            new TagList {{"model", options?.ModelId ?? "default"}});
                    }
                }

                yield return update;
            }
        }
    }
}

/// <summary>Usage for one pass, shared only by that pass's observation and tracking decorators.</summary>
internal sealed class AgentTokenUsage(Action<TokenUsageDiagnostic>? recorded = null)
{
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public long TotalTokens { get; private set; }
    public int Turns { get; private set; }

    public void Observe(UsageDetails? details)
        => recorded?.Invoke(TokenUsageDiagnostic.From(details));

    public void Add(UsageDetails? details)
    {
        Turns++;
        if (details is null) return;
        InputTokens += details.InputTokenCount ?? 0;
        OutputTokens += details.OutputTokenCount ?? 0;
        TotalTokens += details.TotalTokenCount ?? 0;
    }
}

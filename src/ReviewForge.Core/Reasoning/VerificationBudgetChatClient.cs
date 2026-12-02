using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Pipeline;

namespace ReviewForge.Core.Reasoning;

/// <summary>Per-session verification limits, enforced before tool dispatch and across format repair.</summary>
internal sealed class VerificationBudgetChatClient(IChatClient inner, VerifyFindingsOptions limits) : DelegatingChatClient(inner)
{
    private int _Requests;
    private int _ToolCalls;
    private long _Tokens;

    public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (++_Requests > limits.MaxIterations)
            throw new InvalidOperationException("verification model-request budget exhausted");
        var submitted = messages.ToArray();
        // UTF-8 bytes conservatively bound text tokens when provider usage is unavailable.
        var estimatedInput = 128 + Estimate(submitted) + Encoding.UTF8.GetByteCount(options?.Instructions ?? string.Empty)
            + (options?.Tools?.OfType<AIFunction>().Sum(t => 64 + Encoding.UTF8.GetByteCount(t.Name + t.Description + t.JsonSchema.GetRawText())) ?? 0);
        var remaining = limits.MaxTokens - _Tokens - estimatedInput;
        if (remaining <= 0) throw new InvalidOperationException("verification token budget exhausted");
        var bounded = options?.Clone() ?? new ChatOptions();
        bounded.MaxOutputTokens = (int)Math.Min(bounded.MaxOutputTokens ?? 4096, remaining);
        // Failed requests may have consumed tokens; keep the reservation when usage is unknown.
        var reserved = estimatedInput + bounded.MaxOutputTokens.Value;
        _Tokens += reserved;
        var response = await base.GetResponseAsync(submitted, bounded, cancellationToken).ConfigureAwait(false);
        var consumed = response.Usage?.TotalTokenCount
            ?? ((response.Usage?.InputTokenCount ?? estimatedInput) + (response.Usage?.OutputTokenCount ?? Estimate(response.Messages)));
        _Tokens += consumed - reserved;
        if (_Tokens > limits.MaxTokens) throw new InvalidOperationException("verification token budget exhausted");
        _ToolCalls += response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count();
        if (_ToolCalls > limits.MaxToolCalls)
            throw new InvalidOperationException("verification tool-call budget exhausted");
        return response;
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Buffer the provider response so an oversized tool batch cannot start executing.
        var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
        foreach (var update in response.ToChatResponseUpdates()) yield return update;
    }

    private static long Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(m => 64 + m.Contents.Sum(c => (long)Encoding.UTF8.GetByteCount(c switch
    {
        TextContent text => text.Text ?? string.Empty,
        TextReasoningContent reasoning => reasoning.Text ?? string.Empty,
        FunctionCallContent call => call.Name + JsonSerializer.Serialize(call.Arguments),
        FunctionResultContent { Result: string result } => result,
        FunctionResultContent { Result: JsonElement result } => result.GetRawText(),
        _ => string.Empty,
    })));
}

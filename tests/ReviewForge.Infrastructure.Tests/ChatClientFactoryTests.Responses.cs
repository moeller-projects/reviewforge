using System.Net;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Chat;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public partial class ChatClientFactoryTests
{
    [Theory]
    [InlineData(ChatProviderKind.OpenAi, false)]
    [InlineData(ChatProviderKind.OpenAi, true)]
    [InlineData(ChatProviderKind.OpenAiCodex, false)]
    [InlineData(ChatProviderKind.OpenAiCodex, true)]
    public async Task Stateless_tool_turn_replays_encrypted_reasoning_and_item_identity(
        ChatProviderKind provider, bool serializeHistory)
    {
        using var environment = new ResponsesFactoryEnvironment();
        const string reasoning = """
            {"type":"reasoning","id":"rs_1","summary":[{"type":"summary_text","text":"inspect source"}],"encrypted_content":"opaque-reasoning"}
            """;
        const string call = """
            {"type":"function_call","id":"fc_1","call_id":"call_1","name":"echo","arguments":"{\"value\":\"ok\"}","status":"completed"}
            """;
        var firstResponse = ResponsePayload($"[{reasoning},{call}]");
        var firstStream = $$"""
            event: response.created
            data: {"type":"response.created","sequence_number":0,"response":{{ResponsePayload("[]", status: "in_progress")}}}

            event: response.reasoning_summary_text.delta
            data: {"type":"response.reasoning_summary_text.delta","sequence_number":1,"item_id":"rs_1","output_index":0,"summary_index":0,"delta":"inspect "}

            event: response.reasoning_summary_text.delta
            data: {"type":"response.reasoning_summary_text.delta","sequence_number":2,"item_id":"rs_1","output_index":0,"summary_index":0,"delta":"source"}

            event: response.output_item.done
            data: {"type":"response.output_item.done","sequence_number":3,"output_index":0,"item":{{reasoning}}}

            event: response.output_item.done
            data: {"type":"response.output_item.done","sequence_number":4,"output_index":1,"item":{{call}}}

            event: response.completed
            data: {"type":"response.completed","sequence_number":5,"response":{{firstResponse}}}

            """;
        using var handler = new SequencedResponseHandler(
            ProviderResponse(provider, firstResponse, firstStream),
            ProviderResponse(provider, ResponsePayload("[]")));
        using var factory = environment.CreateFactory(provider, handler);
        var client = factory.Create(ChatTier.Full);
        var options = new ChatOptions
        {
            ModelId = "gpt-5",
            Tools = [AIFunctionFactory.Create(Echo, "echo")],
            RawRepresentationFactory = _ => new CreateResponseOptions { Instructions = "keep raw options" },
        };
        List<ChatMessage> history = [new(ChatRole.User, "inspect")];
        var response = await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);
        Assert.Null(response.ConversationId);
        var content = Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>());
        Assert.Equal("inspect source", content.Text);
        Assert.Equal("opaque-reasoning", content.ProtectedData);
        Assert.Equal("rs_1", content.AdditionalProperties!["reasoningItemId"]?.ToString());
        Assert.Equal("call_1", Assert.Single(response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>()).CallId);
        history.AddRange(response.Messages);
        history.Add(new(ChatRole.Tool, [new FunctionResultContent("call_1", new Dictionary<string, object?> { ["value"] = "ok" })]));
        if (serializeHistory)
        {
            history = JsonSerializer.Deserialize<List<ChatMessage>>(JsonSerializer.Serialize(history))!;
            var restored = Assert.Single(history.SelectMany(m => m.Contents).OfType<TextReasoningContent>());
            Assert.Equal("opaque-reasoning", restored.ProtectedData);
            Assert.Equal("rs_1", restored.AdditionalProperties!["reasoningItemId"]?.ToString());
        }
        await client.GetResponseAsync(history, options, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.RequestBodies.Count);
        foreach (var request in handler.RequestBodies)
        {
            using var body = JsonDocument.Parse(request);
            Assert.False(body.RootElement.GetProperty("store").GetBoolean());
            Assert.False(body.RootElement.TryGetProperty("previous_response_id", out _));
            Assert.False(body.RootElement.TryGetProperty("conversation", out _));
            Assert.Equal("keep raw options", body.RootElement.GetProperty("instructions").GetString());
            if (provider == ChatProviderKind.OpenAiCodex)
                Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        }
        using var replay = JsonDocument.Parse(handler.RequestBodies[1]);
        var items = replay.RootElement.GetProperty("input").EnumerateArray().ToArray();
        var replayedReasoning = Assert.Single(items, item => item.GetProperty("type").GetString() == "reasoning");
        Assert.Equal("rs_1", replayedReasoning.GetProperty("id").GetString());
        Assert.Equal("opaque-reasoning", replayedReasoning.GetProperty("encrypted_content").GetString());
        var replayedCall = Assert.Single(items, item => item.GetProperty("type").GetString() == "function_call");
        Assert.Equal("call_1", replayedCall.GetProperty("call_id").GetString());
        Assert.Equal("echo", replayedCall.GetProperty("name").GetString());
        using var arguments = JsonDocument.Parse(replayedCall.GetProperty("arguments").GetString()!);
        Assert.Equal("ok", arguments.RootElement.GetProperty("value").GetString());
        var result = Assert.Single(items, item => item.GetProperty("type").GetString() == "function_call_output");
        Assert.Equal("call_1", result.GetProperty("call_id").GetString());
        using var output = JsonDocument.Parse(result.GetProperty("output").GetString()!);
        Assert.Equal("ok", output.RootElement.GetProperty("value").GetString());
    }

    [Theory]
    [InlineData(ChatProviderKind.OpenAi, false, false)]
    [InlineData(ChatProviderKind.OpenAi, true, false)]
    [InlineData(ChatProviderKind.OpenAi, true, true)]
    [InlineData(ChatProviderKind.OpenAiCodex, false, false)]
    [InlineData(ChatProviderKind.OpenAiCodex, true, false)]
    [InlineData(ChatProviderKind.OpenAiCodex, true, true)]
    public async Task Factory_maps_optional_usage_and_typed_cached_and_reasoning_counts(
        ChatProviderKind provider, bool hasUsage, bool hasDetails)
    {
        using var environment = new ResponsesFactoryEnvironment();
        var details = hasDetails
            ? ",\"input_tokens_details\":{\"cached_tokens\":3},\"output_tokens_details\":{\"reasoning_tokens\":5}"
            : "";
        var usage = hasUsage ? $",\"usage\":{{\"input_tokens\":12,\"output_tokens\":8,\"total_tokens\":20{details}}}" : "";
        using var handler = new SequencedResponseHandler(ProviderResponse(provider, ResponsePayload("[]", usage)));
        using var factory = environment.CreateFactory(provider, handler);
        var response = await factory.Create(ChatTier.Full).GetResponseAsync([new(ChatRole.User, "review")],
            new ChatOptions { ModelId = "gpt-5" }, TestContext.Current.CancellationToken);
        Assert.Equal(hasUsage ? (long?)12 : null, response.Usage?.InputTokenCount);
        Assert.Equal(hasUsage ? (long?)8 : null, response.Usage?.OutputTokenCount);
        Assert.Equal(hasUsage ? (long?)20 : null, response.Usage?.TotalTokenCount);
        Assert.Equal(hasDetails ? (long?)3 : null, response.Usage?.CachedInputTokenCount);
        Assert.Equal(hasDetails ? (long?)5 : null, response.Usage?.ReasoningTokenCount);
        if (!hasUsage) Assert.Null(response.Usage);
        Assert.Single(handler.RequestBodies);
    }

    private static string ResponsePayload(string output, string usage = "", string status = "completed")
        => $"{{\"id\":\"resp_1\",\"object\":\"response\",\"created_at\":1760000000,\"status\":\"{status}\",\"model\":\"gpt-5\",\"output\":{output}{usage}}}";

    private static HttpResponseMessage ProviderResponse(ChatProviderKind provider, string json, string? stream = null)
        => new(HttpStatusCode.OK)
        {
            Content = provider == ChatProviderKind.OpenAiCodex
                ? new StringContent((stream ?? $"event: response.completed\ndata: {{\"type\":\"response.completed\",\"sequence_number\":0,\"response\":{json}}}") + "\n\n", null, "text/event-stream")
                : new StringContent(json, null, "application/json"),
        };

    private sealed class ResponsesFactoryEnvironment : IDisposable
    {
        private readonly string? _PreviousKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        private readonly string _Directory = Path.Combine(Path.GetTempPath(), "reviewforge-responses-" + Guid.NewGuid().ToString("N"));

        public ResponsesFactoryEnvironment()
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", "test-key");
            Directory.CreateDirectory(_Directory);
            File.WriteAllText(Path.Combine(_Directory, "auth.json"), JsonSerializer.Serialize(new { tokens = new
            {
                access_token = CodexCredentialTests.Jwt(DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()),
                refresh_token = "refresh", account_id = "account",
            } }));
        }

        public ChatClientFactory CreateFactory(ChatProviderKind provider, HttpMessageHandler handler)
            => new(new ChatProviderOptions { Provider = provider, Model = "gpt-5", CredentialPath = Path.Combine(_Directory, "auth.json") }, handler);

        public void Dispose()
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", _PreviousKey);
            Directory.Delete(_Directory, true);
        }
    }
}

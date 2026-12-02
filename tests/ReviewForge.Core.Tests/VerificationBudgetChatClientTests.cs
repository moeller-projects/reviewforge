using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class VerificationBudgetChatClientTests
{
    private static ChatMessage[] Prompt(string text = "verify") => [new(ChatRole.User, text)];

    [Fact]
    public async Task Request_limit_is_shared_across_calls_and_format_repair()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Text("malformed"));
        var client = new VerificationBudgetChatClient(script, new() { MaxIterations = 1 });
        await client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task Excessive_tool_batch_is_refused_before_tools_can_execute()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(
            ("ReadFile", new Dictionary<string, object?> { ["path"] = "one.cs" }),
            ("ReadFile", new Dictionary<string, object?> { ["path"] = "two.cs" })));
        var client = new VerificationBudgetChatClient(script, new() { MaxToolCalls = 1 });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("tool-call budget", error.Message);
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task Tool_budget_is_aggregate_not_per_turn()
    {
        var call = ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "one.cs" }));
        var client = new VerificationBudgetChatClient(new ScriptedChatClient(call, call), new() { MaxToolCalls = 1 });
        await client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Token_budget_uses_provider_counts_or_conservative_estimates(bool reportsUsage)
    {
        var response = ScriptedChatClient.Text(new string('x', 500));
        if (reportsUsage) response.Usage = new() { InputTokenCount = 100, OutputTokenCount = 500 };
        var client = new VerificationBudgetChatClient(new ScriptedChatClient(response), new() { MaxTokens = 300 });

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains("token budget", error.Message);
    }

    [Fact]
    public async Task Oversized_next_request_is_refused_and_output_allowance_is_bounded()
    {
        var response = ScriptedChatClient.Text("confirmed");
        response.Usage = new() { TotalTokenCount = 400 };
        var script = new ScriptedChatClient(response);
        var client = new VerificationBudgetChatClient(script, new() { MaxTokens = 1000 });
        await client.GetResponseAsync(Prompt(), new() { MaxOutputTokens = 20 }, TestContext.Current.CancellationToken);
        Assert.Equal(20, script.ReceivedOptions[0]!.MaxOutputTokens);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(new string('x', 700)), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, script.Calls);
    }

    [Fact]
    public async Task Failed_provider_attempt_keeps_its_reserved_token_allowance()
    {
        var script = new ScriptedChatClient { ThrowOnResponse = new HttpRequestException("transport failed") };
        var client = new VerificationBudgetChatClient(script, new() { MaxTokens = 10_000 });
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken));
        script.ThrowOnResponse = null;

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(Prompt(new string('x', 6_000)), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(1, script.ResponseAttempts);
        Assert.Equal(0, script.Calls);
    }

    [Fact]
    public async Task Token_estimate_includes_tool_arguments_results_reasoning_and_instructions()
    {
        using var json = JsonDocument.Parse("\"" + new string('x', 500) + "\"");
        var script = new ScriptedChatClient();
        var client = new VerificationBudgetChatClient(script, new() { MaxTokens = 300 });
        ChatMessage[] messages = [new(ChatRole.Assistant,
            [new FunctionCallContent("read", "ReadFile", new Dictionary<string, object?> { ["path"] = "code.cs" }),
             new TextReasoningContent("inspect"), new AIContent()]),
            new(ChatRole.Tool, [new FunctionResultContent("read", json.RootElement), new FunctionResultContent("other", "result")])];

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetResponseAsync(messages,
            new() { Instructions = "verification policy", Tools = [AIFunctionFactory.Create(() => "read", "read")] }, TestContext.Current.CancellationToken));
        Assert.Equal(0, script.Calls);
    }

    [Fact]
    public void Verification_budget_options_validate_ranges()
    {
        static bool Valid(VerifyFindingsOptions options) => Validator.TryValidateObject(
            options, new(options), [], validateAllProperties: true);
        Assert.True(Valid(new()));
        foreach (var invalid in new VerifyFindingsOptions[]
        {
            new() { MaxIterations = 0 }, new() { MaxIterations = 31 },
            new() { MaxToolCalls = 0 }, new() { MaxToolCalls = 101 },
            new() { MaxTokens = 999 }, new() { MaxTokens = 2_000_001 },
        }) Assert.False(Valid(invalid));
    }

    [Fact]
    public async Task Streaming_uses_the_same_limits_as_nonstreaming()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Text("confirmed"));
        var client = new VerificationBudgetChatClient(script, new() { MaxIterations = 1 });
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);
        Assert.NotEmpty(updates);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(Prompt(), cancellationToken: TestContext.Current.CancellationToken)) { }
        });
    }

    [Fact]
    public async Task Cancellation_prevents_a_provider_request()
    {
        var script = new ScriptedChatClient();
        var client = new VerificationBudgetChatClient(script, new());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(Prompt(), cancellationToken: new(true)));
        Assert.Equal(0, script.Calls);
    }
}

using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class TokenUsageDiagnosticTests
{
    [Fact]
    public void Missing_counts_remain_unknown_and_total_can_be_derived_from_known_input_and_output()
    {
        Assert.Equal(new TokenUsageDiagnostic(null, null, null), TokenUsageDiagnostic.From(null));
        Assert.Equal(new TokenUsageDiagnostic(100, 20, 120), TokenUsageDiagnostic.From(new() { InputTokenCount = 100, OutputTokenCount = 20 }));
        Assert.Equal(new TokenUsageDiagnostic(100, null, null), TokenUsageDiagnostic.From(new() { InputTokenCount = 100 }));
        Assert.Equal(new TokenUsageDiagnostic(null, 25, null), new TokenUsageDiagnostic(100, 20, 120).Add(new(null, 5, null)));
        Assert.Equal(new TokenUsageDiagnostic(0, 0, 0), TokenUsageDiagnostic.From(new() { InputTokenCount = 0, OutputTokenCount = 0, TotalTokenCount = 0 }));
        Assert.Equal(150, TokenUsageDiagnostic.From(new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 150 }).TotalTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stage_usage_sums_real_tool_loop_calls_without_counting_the_synthetic_guard(bool missingUsage)
    {
        var read = ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "missing.cs" }));
        read.Usage = new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var done = ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "done" }));
        done.Usage = missingUsage ? null : new() { InputTokenCount = 200, OutputTokenCount = 30, TotalTokenCount = 230 };
        var script = new ScriptedChatClient(read, done);
        var agent = new NativeReviewAgent(new FakeChatClientFactory(script));
        using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        await agent.RunAsync(new("review", new(), new(), Path.GetTempPath(), ToolProfile.Review,
            UsageRecorded: usage => ctx.RecordUsage("ExecuteReasoning", usage)), TestContext.Current.CancellationToken);
        ctx.StageExecutions.Add(new("ExecuteReasoning", DateTimeOffset.UtcNow, null, null, "completed", null));
        Assert.Equal(2, script.Calls);
        Assert.Equal(missingUsage ? new(null, null, null) : new TokenUsageDiagnostic(300, 50, 350),
            Assert.Single(ctx.SnapshotDiagnostics().Stages).Usage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streaming_usage_is_observed_once_or_remains_unknown_when_not_reported(bool reported)
    {
        var script = new ScriptedChatClient
        {
            StreamingUpdates = reported
                ? [new(ChatRole.Assistant, "done"), new(ChatRole.Assistant, [new UsageContent(new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 })])]
                : [new(ChatRole.Assistant, "done")],
        };
        var native = new NativeReviewAgent(new FakeChatClientFactory(script));
        var observations = new List<TokenUsageDiagnostic>();
        var agent = native.CreateAgent(new("review", new(), new(), Path.GetTempPath(), ToolProfile.Review, UsageRecorded: observations.Add));
        await foreach (var update in agent.RunStreamingAsync("review", cancellationToken: TestContext.Current.CancellationToken)) { }
        Assert.Equal(reported ? new(100, 20, 120) : new TokenUsageDiagnostic(null, null, null), Assert.Single(observations));
    }

    [Fact]
    public async Task Completed_provider_calls_are_counted_even_when_a_later_tool_loop_call_fails()
    {
        var response = ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "missing.cs" }));
        response.Usage = new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var failure = new InvalidOperationException("provider failure");
        var script = new ScriptedChatClient(response) { ThrowOnResponse = failure, ThrowOnResponseAfterCalls = 1 };
        var agent = new NativeReviewAgent(new FakeChatClientFactory(script));
        TokenUsageDiagnostic? observed = null;
        var error = await Record.ExceptionAsync(() => agent.RunAsync(new("review", new(), new(), Path.GetTempPath(), ToolProfile.Review,
            UsageRecorded: usage => observed = usage), TestContext.Current.CancellationToken));
        Assert.Same(failure, error);
        Assert.Equal(new TokenUsageDiagnostic(100, 20, 120), observed);
    }

    [Fact]
    public async Task Stage_usage_is_reported()
    {
        var response = ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "done" }));
        response.Usage = new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var agent = new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(response)));
        TokenUsageDiagnostic? observed = null;
        await agent.RunAsync(new("review", new(), new(), Path.GetTempPath(), ToolProfile.Review,
            UsageRecorded: usage => observed = usage), TestContext.Current.CancellationToken);
        Assert.Equal(new TokenUsageDiagnostic(100, 20, 120), observed);
    }
}

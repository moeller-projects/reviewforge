using Microsoft.Extensions.AI;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

// Transport behavior survives retirement of the recording decorators.
public class ModelProfilingTests
{
    [Theory]
    [InlineData(0, 2, "unavailable")]
    [InlineData(1, 2, "partial")]
    [InlineData(2, 2, "complete")]
    public void Historical_usage_reports_missing_and_partial_token_coverage(long reported, long observed, string expected)
        => Assert.Equal(expected, new ReviewForge.Core.Profiling.ModelTokenSummary(null, reported, observed).Coverage);

    [Fact]
    public void Historical_profile_contract_roundtrips_without_inventing_missing_measurements()
    {
        var collector = new ReviewForge.Core.Profiling.ModelProfileCollector(Guid.NewGuid());
        collector.Begin("ExecuteReasoning", ReviewForge.Core.Profiling.ModelCallProfile.Review, "openai", "gpt-5")
            .Complete("completed", new UsageDetails { InputTokenCount = 12, OutputTokenCount = 0 });
        collector.BeginActivity("tool", toolName: "TaskDone").Complete("completed");
        var snapshot = collector.Snapshot();
        var json = System.Text.Json.JsonSerializer.Serialize(snapshot);
        var restored = System.Text.Json.JsonSerializer.Deserialize<ReviewForge.Core.Profiling.ModelProfileSnapshot>(json)!;

        Assert.Equal(snapshot.RunId, restored.RunId);
        Assert.Equal(snapshot.ProfileId, restored.ProfileId);
        Assert.Equal(snapshot.SchemaVersion, restored.SchemaVersion);
        var call = Assert.Single(restored.Calls);
        Assert.Equal(12, call.InputTokens);
        Assert.Equal(0, call.OutputTokens);
        Assert.Null(call.TotalTokens);
        Assert.Null(call.Cost);
        Assert.Equal("provider-not-reported", call.CostCoverage);
        Assert.Equal("sdk-internal-unavailable", call.RetryCoverage);
        Assert.Equal("TaskDone", Assert.Single(restored.Activities!).ToolName);
        Assert.Equal(1, restored.Aggregate!.Activities!["tool"].Completed);
        Assert.Equal("complete", restored.Aggregate.Usage!.InputTokens.Coverage);
        Assert.Equal("unavailable", restored.Aggregate.Usage.TotalTokens.Coverage);
        Assert.Equal(json, System.Text.Json.JsonSerializer.Serialize(restored));
    }

    [Theory]
    [InlineData("transport")]
    [InlineData("cancelled")]
    [InlineData("disposal-only")]
    public async Task Streaming_disposal_preserves_primary_failure_and_surfaces_standalone_disposal_error(string mode)
    {
        Exception? primary = mode == "transport" ? new InvalidOperationException("transport failed")
            : mode == "cancelled" ? new OperationCanceledException("transport cancelled") : null;
        var disposal = new IOException("dispose failed");
        var raw = new ScriptedChatClient { StreamingUpdates = [], ThrowOnStream = primary, ThrowOnStreamDispose = disposal };
        using var client = new RetryingChatClient(raw, _ => false);
        var thrown = await Assert.ThrowsAnyAsync<Exception>(async () =>
        {
            await foreach (var update in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)) { }
        });
        Assert.Same(primary ?? disposal, thrown);
    }

    [Theory]
    [InlineData(ToolProfile.Review)]
    [InlineData(ToolProfile.Triage)]
    [InlineData(ToolProfile.Fix)]
    public async Task Agent_profiles_call_transport_once_and_keep_task_done_guard_local(ToolProfile profile)
    {
        var raw = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone",
            new Dictionary<string, object?> { [profile == ToolProfile.Triage ? "summary" : "reviewSummary"] = "summary" })));
        var agent = new NativeReviewAgent(new FakeChatClientFactory(raw));
        var collector = new ReviewCollector();
        await agent.RunAsync(new("prompt", collector, new(), Path.GetTempPath(), profile,
            AllowedThreadIds: profile == ToolProfile.Triage ? new HashSet<long>() : null,
            WritablePaths: profile == ToolProfile.Fix ? new HashSet<string> { "allowed.cs" } : null),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, raw.Calls);
        Assert.True(collector.Done);
    }
}

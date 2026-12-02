using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public class ExecutionProfilingTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Transient_failures_retry_up_to_three_attempts(bool streaming, bool exhaust)
    {
        var failure = new InvalidOperationException("source");
        var raw = new ScriptedChatClient { ThrowOnResponse = failure, StreamingUpdates = [], ThrowOnStream = failure };
        var retries = 0;
        using var client = new RetryingChatClient(raw, _ => {
            retries++;
            if (!exhaust) { raw.ThrowOnResponse = null; raw.ThrowOnStream = null; }
            return true;
        });
        var observed = await Record.ExceptionAsync(async () => {
            if (streaming) await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)) { }
            else await client.GetResponseAsync([], cancellationToken: TestContext.Current.CancellationToken);
        });
        Assert.Same(exhaust ? failure : null, observed);
        Assert.Equal(exhaust ? 2 : 1, retries);
        Assert.Equal(exhaust ? 3 : 2, streaming ? raw.StreamingCalls : raw.ResponseAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_during_backoff_stops_retries(bool streaming)
    {
        using var cancelled = new CancellationTokenSource();
        var original = new InvalidOperationException("failure");
        var raw = new ScriptedChatClient { ThrowOnResponse = original, StreamingUpdates = [], ThrowOnStream = original };
        var inspected = 0;
        using var client = new RetryingChatClient(raw, _ => { inspected++; cancelled.Cancel(); return true; });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => {
            if (streaming) await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: cancelled.Token)) { }
            else await client.GetResponseAsync([], cancellationToken: cancelled.Token);
        });
        Assert.Equal(1, inspected);
        Assert.Equal(1, streaming ? raw.StreamingCalls : raw.ResponseAttempts);
    }

    [Fact]
    public async Task Synchronous_stream_creation_and_nontransient_failures_remain_original_failures()
    {
        var raw = new ScriptedChatClient();
        using var client = new RetryingChatClient(raw, _ => false);
        await Assert.ThrowsAsync<NotSupportedException>(async () => {
            await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)) { }
        });
        var original = new InvalidOperationException("failure");
        raw.ThrowOnResponse = original;
        Assert.Same(original, await Record.ExceptionAsync(() => client.GetResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_is_not_retried_and_original_exception_survives(bool streaming)
    {
        var original = new OperationCanceledException("cancelled");
        var raw = new ScriptedChatClient { ThrowOnResponse = original, StreamingUpdates = [], ThrowOnStream = original };
        using var client = new RetryingChatClient(raw, _ => throw new Exception("must not inspect cancellation"));
        var actual = await Record.ExceptionAsync(async () => {
            if (streaming) await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken)) { }
            else await client.GetResponseAsync([], cancellationToken: TestContext.Current.CancellationToken);
        });
        Assert.Same(original, actual);
        Assert.Equal(1, streaming ? raw.StreamingCalls : raw.ResponseAttempts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Streaming_failure_after_update_never_retries_and_early_disposal_succeeds(bool fail)
    {
        var original = new InvalidOperationException("failure");
        var raw = new ScriptedChatClient { StreamingUpdates = [new(ChatRole.Assistant, "text")], ThrowOnStream = fail ? original : null };
        using var client = new RetryingChatClient(raw, _ => throw new Exception("must not retry"));
        var updates = 0;
        var actual = await Record.ExceptionAsync(async () => {
            await foreach (var _ in client.GetStreamingResponseAsync([], cancellationToken: TestContext.Current.CancellationToken))
            { updates++; if (!fail) break; }
        });
        Assert.Same(fail ? original : null, actual);
        Assert.Equal(1, updates);
        Assert.Equal(1, raw.StreamingCalls);
    }

    [Theory]
    [InlineData(ToolProfile.Review, false)]
    [InlineData(ToolProfile.Review, true)]
    [InlineData(ToolProfile.Triage, false)]
    [InlineData(ToolProfile.Triage, true)]
    [InlineData(ToolProfile.Fix, false)]
    [InlineData(ToolProfile.Fix, true)]
    public async Task Registered_tools_keep_read_write_and_task_done_behavior(ToolProfile profile, bool streaming)
    {
        var root = Path.Combine(Path.GetTempPath(), $"retired-profile-tools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "A.cs"), "class A {}\n");
        try
        {
            var calls = new List<(string Name, IDictionary<string, object?> Args)>();
            if (profile == ToolProfile.Fix)
            {
                calls.Add(("ReadFileWithHashes", new Dictionary<string, object?> { ["path"] = "A.cs" }));
                calls.Add(("EditFile", new Dictionary<string, object?> { ["path"] = "A.cs", ["edits"] = new[] {
                    new LineEdit(HashLine.Of("class A {}"), null, null, null, "class B {}") } }));
            }
            else
            {
                calls.Add(("ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" }));
                calls.Add(("List", new Dictionary<string, object?>()));
                calls.Add(("Grep", new Dictionary<string, object?> { ["pattern"] = "class" }));
                calls.Add(("repo_file_diff", new Dictionary<string, object?> { ["path"] = "A.cs" }));
                calls.Add(("FindReferences", new Dictionary<string, object?> { ["identifier"] = "A" }));
                calls.Add(("ReadContext", new Dictionary<string, object?> { ["name"] = "context" }));
                if (profile == ToolProfile.Review)
                {
                    calls.Add(("GetRulebook", new Dictionary<string, object?>()));
                    calls.Add(("RecordFinding", new Dictionary<string, object?> { ["ruleId"] = "null-deref", ["title"] = "finding", ["severity"] = "high",
                        ["category"] = "bug", ["description"] = "description", ["snippet"] = "class A {}", ["filePath"] = "A.cs", ["startLine"] = 1 }));
                    calls.Add(("RecordUncertainty", new Dictionary<string, object?> { ["topic"] = "topic", ["question"] = "question" }));
                }
                else calls.Add(("RecordVerdict", new Dictionary<string, object?> { ["threadId"] = 1, ["verdict"] = "OutOfScope", ["evidence"] = "evidence", ["confidence"] = "low" }));
            }
            calls.Add(("TaskDone", new Dictionary<string, object?> { [profile == ToolProfile.Triage ? "summary" : "reviewSummary"] = "summary" }));
            var response = ScriptedChatClient.FunctionCalls(calls.ToArray());
            var raw = new ScriptedChatClient(response) { StreamingUpdates = [new(ChatRole.Assistant, response.Messages[0].Contents)] };
            var request = new AgentRunRequest("prompt", new(), new(), root, profile,
                AllowedThreadIds: profile == ToolProfile.Triage ? new HashSet<long> { 1 } : null,
                WritablePaths: profile == ToolProfile.Fix ? new HashSet<string> { "A.cs" } : null);
            var agent = new NativeReviewAgent(new FakeChatClientFactory(raw)).CreateAgent(request);
            if (streaming) await foreach (var _ in agent.RunStreamingAsync("prompt", cancellationToken: TestContext.Current.CancellationToken)) { }
            else await agent.RunAsync("prompt", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(request.Collector.Done);
            if (profile == ToolProfile.Fix) Assert.Contains("class B", File.ReadAllText(Path.Combine(root, "A.cs")));
            else Assert.Equal("class A {}\n", File.ReadAllText(Path.Combine(root, "A.cs")));
        }
        finally { Directory.Delete(root, true); }
    }
}

using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class AgentTraceTests : IDisposable
{
    private readonly string _Repo = Path.Combine(Path.GetTempPath(), "reviewforge-trace-" + Guid.NewGuid().ToString("N"));
    public AgentTraceTests()
    {
        Directory.CreateDirectory(_Repo);
        File.WriteAllText(Path.Combine(_Repo, "A.cs"), "class TraceFixture {}\n");
    }
    public void Dispose() => Directory.Delete(_Repo, true);

    private AgentRunRequest Request(string prompt = "inspect fixture", AgentTraceCorrelation? correlation = null)
        => new(prompt, new(), new(), _Repo, ToolProfile.Review, TraceCorrelation: correlation);
    private static AgentTraceCorrelation Correlation(AgentTraceStage stage = AgentTraceStage.ExecuteReasoning)
        => new(Guid.NewGuid(), RunKind.Review, stage);
    private static ScriptedChatClient ReadThenAnswer() => new(
        ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" })),
        ScriptedChatClient.Text("visible answer"));

    [Fact]
    public async Task Exports_each_exchange_once_with_correlation_and_no_instruction_block()
    {
        var writer = new FakeAgentTraceWriter();
        var correlation = Correlation();
        var agent = new NativeReviewAgent(new FakeChatClientFactory(ReadThenAnswer()), traceWriter: writer);
        await agent.RunAsync(Request(correlation: correlation), TestContext.Current.CancellationToken);
        var trace = Assert.Single(writer.Traces);
        Assert.Equal(correlation.RunId, trace.RunId);
        Assert.Equal("ExecuteReasoning", trace.Stage);
        Assert.Equal("returned", trace.Outcome);
        Assert.Equal("retained-session-history", trace.HistoryCoverage);
        var parts = trace.Messages.SelectMany(m => m.Contents).ToArray();
        Assert.Single(parts, p => p.Kind == "tool-call" && p.Name == "ReadFile");
        Assert.Single(parts, p => p.Kind == "tool-result" && p.Text.Contains("TraceFixture"));
        Assert.Contains(parts, p => p.Text == "visible answer");
        Assert.DoesNotContain(trace.Messages, m => m.Role == "system");
        Assert.True(trace.EndedAtUtc >= trace.StartedAtUtc);
    }

    [Fact]
    public async Task Uncorrelated_library_pass_and_low_level_agent_are_not_exported()
    {
        var writer = new FakeAgentTraceWriter();
        var native = new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(ScriptedChatClient.Text("done"))), traceWriter: writer);
        await native.RunAsync(Request(), TestContext.Current.CancellationToken);
        var agent = native.CreateAgent(Request(correlation: Correlation()));
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await agent.RunAsync("direct", session, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Empty(writer.Traces);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_failure_does_not_change_success_or_original_agent_failure(bool failingAgent)
    {
        var failure = new InvalidOperationException("private failure");
        var script = new ScriptedChatClient(ScriptedChatClient.Text("done")) { ThrowOnResponse = failingAgent ? failure : null };
        var writer = new FakeAgentTraceWriter { ThrowOnWrite = new IOException("sensitive path") };
        var native = new NativeReviewAgent(new FakeChatClientFactory(script), traceWriter: writer);
        var error = await Record.ExceptionAsync(() => native.RunAsync(Request(correlation: Correlation()), TestContext.Current.CancellationToken));
        if (failingAgent) Assert.Same(failure, error);
        else Assert.Null(error);
        Assert.Single(writer.Traces);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Later_failure_exports_partial_history_without_replacing_failure_or_cancellation(bool cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        Exception failure = cancel ? new OperationCanceledException(cts.Token) : new InvalidOperationException("fixture failure");
        var script = ReadThenAnswer();
        script.ThrowOnResponse = failure;
        script.ThrowOnResponseAfterCalls = 1;
        script.CancelOnResponseFailure = cancel ? cts : null;
        var writer = new FakeAgentTraceWriter();
        var native = new NativeReviewAgent(new FakeChatClientFactory(script), traceWriter: writer);
        var observed = await Record.ExceptionAsync(() => native.RunAsync(Request(correlation: Correlation()), cts.Token));
        Assert.Same(failure, observed);
        var trace = Assert.Single(writer.Traces);
        Assert.Equal(cancel ? "cancelled" : "failed", trace.Outcome);
        Assert.Contains(trace.Messages.SelectMany(m => m.Contents), p => p.Kind == "tool-call" && p.Name == "ReadFile");
        Assert.False(writer.ReceivedCancelledToken);
    }

    [Fact]
    public async Task Verifier_repair_exports_both_turns_in_one_pass()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Text("malformed"),
            ScriptedChatClient.Text("""[{"key":"key","verdict":"confirmed"}]"""));
        var writer = new FakeAgentTraceWriter();
        var native = new NativeReviewAgent(new FakeChatClientFactory(script), traceWriter: writer);
        await native.RunVerificationAsync("verify", new(), _Repo, new(), null, null, null,
            TestContext.Current.CancellationToken, traceCorrelation: Correlation(AgentTraceStage.VerifyFindings));
        var trace = Assert.Single(writer.Traces);
        Assert.Equal("Verification", trace.Profile);
        Assert.Contains(trace.Messages.SelectMany(m => m.Contents), p => p.Text == "malformed");
        Assert.Contains(trace.Messages.SelectMany(m => m.Contents), p => p.Text.Contains("previous answer was not parseable"));
    }

    [Fact]
    public async Task Concurrent_passes_share_run_id_but_not_pass_id_or_content()
    {
        var writer = new FakeAgentTraceWriter();
        var native = new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient()), traceWriter: writer);
        var correlation = Correlation();
        await Task.WhenAll(native.RunAsync(Request("first-private", correlation), TestContext.Current.CancellationToken),
            native.RunAsync(Request("second-private", correlation), TestContext.Current.CancellationToken));
        Assert.Equal(2, writer.Traces.Count);
        Assert.Equal(2, writer.Traces.Select(t => t.PassId).Distinct().Count());
        Assert.All(writer.Traces, t => Assert.Equal(correlation.RunId, t.RunId));
        foreach (var trace in writer.Traces)
        {
            var texts = trace.Messages.SelectMany(m => m.Contents).Select(p => p.Text).ToArray();
            Assert.NotEqual(texts.Contains("first-private"), texts.Contains("second-private"));
        }
    }

    [Fact]
    public async Task Export_deadline_is_independent_and_best_effort()
    {
        var writer = new FakeAgentTraceWriter { WaitForCancellation = true };
        var native = new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient()), traceWriter: writer);
        await native.RunAsync(Request(correlation: Correlation()), TestContext.Current.CancellationToken);
        Assert.Single(writer.Traces);
        Assert.False(writer.ReceivedCancelledToken);
    }
}

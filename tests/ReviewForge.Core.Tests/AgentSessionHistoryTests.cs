using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

/// <summary>
/// Installed-framework characterization at public agent/session boundaries. These tests use
/// synthetic content only; they are not evidence of live-provider reasoning support.
/// </summary>
public sealed class AgentSessionHistoryTests : IDisposable
{
    private readonly string _RepoDir = Path.Combine(Path.GetTempPath(), "reviewforge-history-" + Guid.NewGuid().ToString("N"));

    public AgentSessionHistoryTests()
    {
        Directory.CreateDirectory(_RepoDir);
        File.WriteAllText(Path.Combine(_RepoDir, "A.cs"), "class HistoryEvidence {}\n");
    }

    public void Dispose() => Directory.Delete(_RepoDir, recursive: true);

    [Fact]
    public async Task Native_public_agent_with_explicit_session_retains_tools_and_synthetic_guard()
    {
        var script = new ScriptedChatClient(ReadFile(), Done());
        var collector = new ReviewCollector();
        var native = new NativeReviewAgent(new FakeChatClientFactory(script));
        var agent = Assert.IsType<ChatClientAgent>(native.CreateAgent(new AgentRunRequest(
            "review fixture", collector, new ContextStore(), _RepoDir, ToolProfile.Review)));
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        await agent.RunAsync("review fixture", session, cancellationToken: TestContext.Current.CancellationToken);

        var history = Assert.IsType<InMemoryChatHistoryProvider>(agent.ChatHistoryProvider).GetMessages(session);
        Assert.True(collector.Done);
        Assert.Equal(2, script.Calls);
        AssertExchange(history, "read", "ReadFile", "HistoryEvidence");
        AssertExchange(history, "done", "TaskDone", null);
        Assert.Contains(history, m => m.Role == ChatRole.Assistant && m.Text == "Review already marked as done.");
        Assert.DoesNotContain(history, m => m.Role == ChatRole.System);
        Assert.False(string.IsNullOrWhiteSpace(script.ReceivedOptions[0]!.Instructions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Custom_loop_retains_each_exchange_without_duplicates(bool persistPerCall)
    {
        var script = new ScriptedChatClient(ReadFile(), Done());
        var collector = new ReviewCollector();
        var history = new InMemoryChatHistoryProvider();
        var agent = CreateCustomAgent(script, collector, history, persistPerCall: persistPerCall);
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        await agent.RunAsync("custom fixture", session, cancellationToken: TestContext.Current.CancellationToken);

        var messages = history.GetMessages(session);
        Assert.True(collector.Done);
        Assert.Equal(2, script.Calls); // no second framework-owned tool loop
        Assert.Single(messages, m => m.Role == ChatRole.User && m.Text == "custom fixture");
        Assert.Contains(messages, m => m.Role == ChatRole.Assistant && m.Text == "inspect fixture first");
        AssertExchange(messages, "read", "ReadFile", "HistoryEvidence");
        AssertExchange(messages, "done", "TaskDone", null);
        Assert.Contains(messages, m => m.Text == "Review already marked as done.");
        Assert.DoesNotContain(messages, m => m.Text == "fixture instructions");
        Assert.All(script.ReceivedOptions, o =>
        {
            Assert.Equal("fixture instructions", o!.Instructions);
            Assert.Null(o.ConversationId); // local-history sentinel must not reach the leaf
        });
        var secondRequest = script.Received[1];
        Assert.Single(secondRequest.SelectMany(m => m.Contents).OfType<FunctionCallContent>(), c => c.CallId == "read");
        Assert.Single(secondRequest.SelectMany(m => m.Contents).OfType<FunctionResultContent>(), c => c.CallId == "read");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Successful_exchange_survives_later_failure_or_cancellation(bool cancel)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var script = new ScriptedChatClient(ReadFile(), Call("stop", "Stop", []));
        var history = new InMemoryChatHistoryProvider();
        Exception failure = cancel ? new OperationCanceledException(cts.Token) : new InvalidOperationException("fixture failure");
        var stop = AIFunctionFactory.Create(() =>
        {
            script.ThrowOnResponse = failure;
            if (cancel) cts.Cancel();
            return "stop executed";
        }, "Stop");
        var agent = CreateCustomAgent(script, new ReviewCollector(), history, extraTool: stop);
        var session = await agent.CreateSessionAsync(cancellationToken: cts.Token);

        var observed = await Record.ExceptionAsync(async () =>
            await agent.RunAsync("partial fixture", session, cancellationToken: cts.Token));

        Assert.NotNull(observed);
        if (cancel) Assert.IsAssignableFrom<OperationCanceledException>(observed);
        else Assert.Same(failure, observed);
        var messages = history.GetMessages(session);
        Assert.Contains(messages, m => m.Text == "partial fixture");
        AssertExchange(messages, "read", "ReadFile", "HistoryEvidence");
        Assert.Single(messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>(), c => c.CallId == "stop");
        Assert.DoesNotContain(messages, m => m.Text == "Review already marked as done.");
        // Do not require a Stop result: execution alone does not guarantee persistence when
        // the following service call fails. The preceding *successful* exchange is the contract.
    }

    [Fact]
    public async Task Persistence_outside_the_custom_tool_loop_cannot_retain_intermediate_success_on_failure()
    {
        var failure = new InvalidOperationException("fixture failure");
        var script = new ScriptedChatClient(ReadFile(), Call("stop", "Stop", []));
        var stop = AIFunctionFactory.Create(() =>
        {
            script.ThrowOnResponse = failure;
            return "stop executed";
        }, "Stop");
        var history = new InMemoryChatHistoryProvider();
        var agent = CreateCustomAgent(script, new ReviewCollector(), history, extraTool: stop, persistenceOutsideLoop: true);
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await agent.RunAsync("misplaced persistence", session, cancellationToken: TestContext.Current.CancellationToken));

        // Tool execution did happen: the second leaf request contains the real read result.
        AssertExchange(script.Received[1], "read", "ReadFile", "HistoryEvidence");
        // But the outer persister never received a successful aggregated response.
        Assert.DoesNotContain(history.GetMessages(session).SelectMany(m => m.Contents), c => c is FunctionCallContent);
    }

    [Fact]
    public async Task Custom_iteration_limit_is_not_restarted_by_an_outer_framework_loop()
    {
        var script = new ScriptedChatClient(Enumerable.Range(0, 20)
            .Select(i => Call($"read-{i}", "ReadFile", new() { ["path"] = "A.cs" })).ToArray());
        var collector = new ReviewCollector();
        var history = new InMemoryChatHistoryProvider();
        var agent = CreateCustomAgent(script, collector, history, maximumIterations: 2);
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        await agent.RunAsync("bounded fixture", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(collector.Done);
        // The installed invoker performs two tool rounds plus a final completion request
        // without invoking further tools. An outer loop must not restart that budget.
        Assert.Equal(3, script.Calls);
        Assert.Equal(2, history.GetMessages(session).SelectMany(m => m.Contents).OfType<FunctionResultContent>().Count());
        var calls = history.GetMessages(session).SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
        Assert.NotEmpty(calls);
        Assert.Equal(calls.Count, calls.Select(c => c.CallId).Distinct().Count());
    }

    [Fact]
    public async Task Codex_style_stream_aggregation_retains_typed_reasoning_and_isolates_parallel_sessions()
    {
        var script = new ScriptedChatClient
        {
            StreamingUpdates =
            [
                new(ChatRole.Assistant, [new TextReasoningContent("readable summary") { ProtectedData = "opaque fixture" }]) { MessageId = "answer" },
                new(ChatRole.Assistant, "visible answer") { MessageId = "answer" },
            ],
        };
        // Same public aggregation operation as CodexStreamingChatClient, without making
        // Core.Tests depend on the Infrastructure assembly or an external endpoint.
        using var streaming = new AggregatingStreamingClient(script);
        var history = new InMemoryChatHistoryProvider();
        var agent = CreateCustomAgent(streaming, new ReviewCollector(), history);
        var first = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var second = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);

        await Task.WhenAll(
            agent.RunAsync("first private fixture", first, cancellationToken: TestContext.Current.CancellationToken),
            agent.RunAsync("second private fixture", second, cancellationToken: TestContext.Current.CancellationToken));

        foreach (var (session, own, other) in new[]
        {
            (first, "first private fixture", "second private fixture"),
            (second, "second private fixture", "first private fixture"),
        })
        {
            var messages = history.GetMessages(session);
            Assert.Contains(messages, m => m.Text == own);
            Assert.DoesNotContain(messages, m => m.Text == other);
            Assert.Contains(messages, m => m.Text == "visible answer");
            var reasoning = Assert.Single(messages.SelectMany(m => m.Contents).OfType<TextReasoningContent>());
            Assert.Equal("readable summary", reasoning.Text);
            Assert.Equal("opaque fixture", reasoning.ProtectedData);
            // History is not a safe durable projection: opaque data is retained by design.
        }
    }

    [Fact]
    public async Task Native_agent_compacts_model_context_and_preserves_archival_history()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Text("new answer"));
        var native = new NativeReviewAgent(new FakeChatClientFactory(script), new AgentOptions { MaxContextTokens = 1 });
        var agent = Assert.IsType<ChatClientAgent>(native.CreateAgent(new AgentRunRequest(
            "current turn", new(), new(), _RepoDir, ToolProfile.Review)));
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var history = Assert.IsType<InMemoryChatHistoryProvider>(agent.ChatHistoryProvider);
        history.SetMessages(session,
        [
            new(ChatRole.User, "old turn one " + new string('a', 2000)), new(ChatRole.Assistant, "old answer one"),
            new(ChatRole.User, "old turn two " + new string('b', 2000)), new(ChatRole.Assistant, "old answer two"),
            new(ChatRole.User, "recent turn"), new(ChatRole.Assistant, "recent answer"),
        ]);

        await agent.RunAsync("current turn", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(script.Received.Single(), m => m.Text.StartsWith("old turn", StringComparison.Ordinal));
        Assert.Contains(script.Received.Single(), m => m.Text == "current turn");
        Assert.Contains(history.GetMessages(session), m => m.Text.StartsWith("old turn one", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Sliding_window_compacts_model_context_without_reducing_in_memory_history()
    {
        var script = new ScriptedChatClient(ScriptedChatClient.Text("new answer"));
        var history = new InMemoryChatHistoryProvider();
        var agent = CreateCustomAgent(script, new ReviewCollector(), history, compact: true);
        var session = await agent.CreateSessionAsync(cancellationToken: TestContext.Current.CancellationToken);
        history.SetMessages(session,
        [
            new(ChatRole.User, "old turn one " + new string('a', 2000)), new(ChatRole.Assistant, "old answer one"),
            new(ChatRole.User, "old turn two " + new string('b', 2000)), new(ChatRole.Assistant, "old answer two"),
            new(ChatRole.User, "recent turn"), new(ChatRole.Assistant, "recent answer"),
        ]);

        await agent.RunAsync("current turn", session, cancellationToken: TestContext.Current.CancellationToken);

        Assert.DoesNotContain(script.Received.Single(), m => m.Text.StartsWith("old turn", StringComparison.Ordinal));
        Assert.Contains(script.Received.Single(), m => m.Text == "current turn");
        Assert.Contains(history.GetMessages(session), m => m.Text.StartsWith("old turn one", StringComparison.Ordinal));
        Assert.Contains(history.GetMessages(session), m => m.Text == "new answer");
    }

    private ChatClientAgent CreateCustomAgent(IChatClient leaf, ReviewCollector collector,
        InMemoryChatHistoryProvider history, bool persistPerCall = true, int maximumIterations = 10,
        AIFunction? extraTool = null, bool compact = false, bool persistenceOutsideLoop = false)
    {
        var repo = new RepoReadTools(_RepoDir);
        var review = new ReviewTools(collector, new ContextStore());
        var tools = new List<AITool>
        {
            AIFunctionFactory.Create(repo.ReadFile), AIFunctionFactory.Create(review.TaskDone),
        };
        if (extraTool is not null) tools.Add(extraTool);
        // Mirror NativeReviewAgent's custom invocation/retry/guard stack. No production
        // configuration is changed by this proof. Builder registration is outer-to-inner.
        var builder = new ChatClientBuilder(new RetryingChatClient(
            new TaskDoneGuardChatClient(collector, leaf), _ => false));
        if (persistPerCall && persistenceOutsideLoop) builder.UsePerServiceCallChatHistoryPersistence();
        builder.UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = maximumIterations);
        if (persistPerCall && !persistenceOutsideLoop) builder.UsePerServiceCallChatHistoryPersistence();
        if (compact) builder.UseAIContextProviders(new CompactionProvider(new SlidingWindowCompactionStrategy(
            CompactionTriggers.TokensExceed(1), minimumPreservedTurns: 1)));
        return builder.Build().AsAIAgent(new ChatClientAgentOptions
        {
            UseProvidedChatClientAsIs = true,
            RequirePerServiceCallChatHistoryPersistence = persistPerCall,
            ChatHistoryProvider = history,
            ChatOptions = new ChatOptions { Instructions = "fixture instructions", Tools = tools },
        });
    }

    // Single-use transport double for this framework characterization, not a new recorder.
    private sealed class AggregatingStreamingClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        public override Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
            => GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);
    }

    private static ChatResponse ReadFile() => new(new ChatMessage(ChatRole.Assistant,
    [
        new TextContent("inspect fixture first"),
        new FunctionCallContent("read", "ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" }),
    ]));
    private static ChatResponse Done() => Call("done", "TaskDone", new() { ["reviewSummary"] = "fixture complete" });
    private static ChatResponse Call(string id, string name, Dictionary<string, object?> args)
        => new(new ChatMessage(ChatRole.Assistant, [new FunctionCallContent(id, name, args)]));

    private static void AssertExchange(IEnumerable<ChatMessage> history, string id, string name, string? resultText)
    {
        var contents = history.SelectMany(m => m.Contents).ToList();
        var call = Assert.Single(contents.OfType<FunctionCallContent>(), c => c.CallId == id);
        Assert.Equal(name, call.Name);
        var result = Assert.Single(contents.OfType<FunctionResultContent>(), r => r.CallId == id);
        Assert.True(contents.IndexOf(call) < contents.IndexOf(result));
        if (resultText is not null) Assert.Contains(resultText, result.Result?.ToString());
    }
}

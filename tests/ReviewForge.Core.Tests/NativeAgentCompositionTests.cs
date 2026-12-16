using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

// Characterize composition through the existing facade, not private builder details.
public sealed class NativeAgentCompositionTests : IDisposable
{
    private readonly string _Repo = Path.Combine(Path.GetTempPath(), "reviewforge-composition-" + Guid.NewGuid().ToString("N"));

    public NativeAgentCompositionTests()
    {
        Directory.CreateDirectory(_Repo);
        File.WriteAllText(Path.Combine(_Repo, "A.cs"), "original\n");
    }

    public void Dispose() => Directory.Delete(_Repo, true);

    [Theory]
    [InlineData(ToolProfile.Review, ChatTier.Full, ChatTier.Full)]
    [InlineData(ToolProfile.Review, ChatTier.Fast, ChatTier.Fast)]
    [InlineData(ToolProfile.Triage, ChatTier.Fast, ChatTier.Full)]
    [InlineData(ToolProfile.Fix, ChatTier.Full, ChatTier.Fast)]
    [InlineData(ToolProfile.Verification, ChatTier.Full, ChatTier.Fast)]
    public async Task Profiles_expose_exact_tool_contracts_and_route_both_client_and_options(
        ToolProfile profile, ChatTier requestedTier, ChatTier expectedTier)
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("""[{"key":"key","verdict":"confirmed"}]"""));
        var factory = new FakeChatClientFactory(chat, model: "full-model", fastModel: "fast-model");
        var collector = new ReviewCollector();
        var context = new ContextStore();
        var request = new AgentRunRequest("inspect", collector, context, _Repo, profile,
            AllowedThreadIds: profile == ToolProfile.Triage ? new HashSet<long> { 1 } : null,
            WritablePaths: profile == ToolProfile.Fix ? new HashSet<string> { "A.cs" } : null,
            Tier: requestedTier, VerificationOptions: profile == ToolProfile.Verification ? new() : null);

        await new NativeReviewAgent(factory).RunAsync(request, TestContext.Current.CancellationToken);

        Assert.Equal(expectedTier, Assert.Single(factory.RequestedTiers));
        var options = Assert.Single(chat.ReceivedOptions)!;
        Assert.Equal(expectedTier == ChatTier.Full ? "full-model" : "fast-model", options.ModelId);
        var repo = new RepoReadTools(_Repo);
        var review = new ReviewTools(collector, context);
        var triage = new TriageTools(collector, new HashSet<long> { 1 });
        var editor = new HashLineEditor(new RepoPathGuard(_Repo), new HashSet<string> { "A.cs" });
        AIFunction[] readTools =
        [
            AIFunctionFactory.Create(repo.ReadFile), AIFunctionFactory.Create(repo.List),
            AIFunctionFactory.Create(repo.Grep), AIFunctionFactory.Create(repo.FileDiff, "repo_file_diff"),
            AIFunctionFactory.Create(repo.FindReferences), AIFunctionFactory.Create(review.ReadContext),
        ];
        AIFunction[] expected = profile switch
        {
            ToolProfile.Review => [.. readTools, AIFunctionFactory.Create(review.GetRulebook),
                AIFunctionFactory.Create(review.RecordFinding), AIFunctionFactory.Create(review.RecordUncertainty),
                AIFunctionFactory.Create(review.TaskDone)],
            ToolProfile.Triage => [.. readTools, AIFunctionFactory.Create(triage.RecordVerdict), AIFunctionFactory.Create(triage.TaskDone)],
            ToolProfile.Fix => [AIFunctionFactory.Create(editor.ReadFileWithHashes), AIFunctionFactory.Create(editor.EditFile),
                AIFunctionFactory.Create(review.TaskDone)],
            _ => readTools,
        };
        var actual = options.Tools!.Cast<AIFunction>().ToArray();
        Assert.Equal(expected.Select(t => t.Name), actual.Select(t => t.Name));
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i].Description, actual[i].Description);
            Assert.Equal(expected[i].JsonSchema.GetRawText(), actual[i].JsonSchema.GetRawText());
        }
    }

    [Fact]
    public async Task Prebuilt_agents_keep_their_own_context_collector_and_done_guard()
    {
        var chat = new ScriptedChatClient();
        var native = new NativeReviewAgent(new FakeChatClientFactory(chat));
        var firstCollector = new ReviewCollector();
        var secondCollector = new ReviewCollector();
        var firstContext = new ContextStore();
        firstContext.Put("evidence", "first-private-context");
        var secondContext = new ContextStore();
        secondContext.Put("evidence", "second-private-context");
        var first = native.CreateAgent(new("first", firstCollector, firstContext, _Repo, ToolProfile.Review));
        var second = native.CreateAgent(new("second", secondCollector, secondContext, _Repo, ToolProfile.Review));

        foreach (var (agent, collector, own, other) in new[]
        {
            (first, firstCollector, "first-private-context", "second-private-context"),
            (second, secondCollector, "second-private-context", "first-private-context"),
        })
        {
            chat.Reset(
                ScriptedChatClient.FunctionCalls(("ReadContext", new Dictionary<string, object?> { ["name"] = "evidence" })),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = own })));
            await agent.RunAsync("inspect", cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(collector.Done);
            Assert.Equal(own, collector.ToResult("fixture", null).Narrative.ReviewSummary);
            var results = chat.Received.Last().SelectMany(m => m.Contents).OfType<FunctionResultContent>();
            Assert.Contains(results, r => r.Result?.ToString()?.Contains(own) == true);
            Assert.DoesNotContain(results, r => r.Result?.ToString()?.Contains(other) == true);
            if (ReferenceEquals(collector, firstCollector)) Assert.False(secondCollector.Done);
        }
        Assert.Equal(4, chat.Calls); // Each pass stops at its own synthetic guard.
    }

    [Fact]
    public async Task Fix_result_retains_the_executing_editor_and_aggregated_usage_without_leaking_to_next_pass()
    {
        var edit = ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        {
            ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(HashLine.Of("original"), null, null, null, "changed") },
        }));
        edit.Usage = new() { InputTokenCount = 10, OutputTokenCount = 2, TotalTokenCount = 12 };
        var done = ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "fixed" }));
        done.Usage = new() { InputTokenCount = 20, OutputTokenCount = 3, TotalTokenCount = 23 };
        var chat = new ScriptedChatClient(edit, done);
        var native = new NativeReviewAgent(new FakeChatClientFactory(chat));

        var first = await native.RunWithEditToolsAsync("fix", new(), new(), _Repo, new HashSet<string> { "A.cs" }, 3,
            TestContext.Current.CancellationToken);

        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(_Repo, "A.cs")));
        Assert.NotNull(first.Editor.GetSessionChange("A.cs"));
        Assert.Equal(30, first.InputTokens);
        Assert.Equal(5, first.OutputTokens);
        chat.Reset(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "no change" })));
        var second = await native.RunWithEditToolsAsync("fix again", new(), new(), _Repo, new HashSet<string> { "A.cs" }, 3,
            TestContext.Current.CancellationToken);
        Assert.NotSame(first.Editor, second.Editor);
        Assert.Null(second.Editor.GetSessionChange("A.cs"));
        Assert.Equal(0, second.InputTokens);
        Assert.Equal(0, second.OutputTokens);
        first.Editor.RevertFile("A.cs");
        Assert.Equal("original\n", File.ReadAllText(Path.Combine(_Repo, "A.cs")));
    }
}

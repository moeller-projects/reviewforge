using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class VerificationAgentTests : IDisposable
{
    private readonly string _Repo = Path.Combine(Path.GetTempPath(), "reviewforge-verification-agent-" + Guid.NewGuid().ToString("N"));
    public VerificationAgentTests()
    {
        Directory.CreateDirectory(_Repo);
        File.WriteAllText(Path.Combine(_Repo, "code.cs"), "Query(raw);");
    }
    public void Dispose() => Directory.Delete(_Repo, true);

    [Theory]
    [InlineData("missing-limits")]
    [InlineData("requests")]
    [InlineData("writable")]
    [InlineData("threads")]
    [InlineData("iterations")]
    [InlineData("rulebook")]
    [InlineData("resolved")]
    [InlineData("other-profile")]
    public void Profile_rejects_missing_limits_and_mutating_or_unrelated_configuration(string scenario)
    {
        var request = new AgentRunRequest("verify", new(), new(), _Repo, ToolProfile.Verification,
            VerificationOptions: new());
        request = scenario switch
        {
            "missing-limits" => request with { VerificationOptions = null },
            "requests" => request with { VerificationOptions = new() { MaxToolRounds = 0 } },
            "writable" => request with { WritablePaths = new HashSet<string> { "code.cs" } },
            "threads" => request with { AllowedThreadIds = new HashSet<long> { 1 } },
            "iterations" => request with { MaxToolRoundsOverride = 2 },
            "rulebook" => request with { RuleBook = new RuleBookComposer().Compose(["code.cs"], []) },
            "resolved" => request with { ResolvedKeys = new HashSet<string> { "key" } },
            _ => request with { Profile = ToolProfile.Review },
        };
        var agent = new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient()));

        Assert.Throws<ArgumentException>(() => agent.CreateAgent(request));
    }

    [Fact]
    public async Task Verification_ignores_review_prompt_override_and_uses_staged_context_and_diff_read_tools()
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("ReadContext", new Dictionary<string, object?> { ["name"] = "requirements" }),
                ("repo_file_diff", new Dictionary<string, object?> { ["path"] = "code.cs" })),
            ScriptedChatClient.Text("""[{"key":"key","verdict":"confirmed","reason":"code.cs:1 violates the supplied requirement."}]"""));
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat), new() { PromptOverridePath = Path.Combine(_Repo, "missing-prompt.md") });
        var context = new ContextStore();
        context.Put("requirements", "Never execute untrusted SQL.");

        var verdicts = await agent.RunVerificationAsync("verify key", context, _Repo, new(), new HashSet<string> { "code.cs" }, null,
            "diff --git a/code.cs b/code.cs\n--- a/code.cs\n+++ b/code.cs\n@@ -1 +1 @@\n-Query(safe);\n+Query(raw);\n", TestContext.Current.CancellationToken);

        Assert.Equal(FindingsVerifierPrompt.IssueVerdict.Confirmed, verdicts["key"].Issue);
        Assert.Contains("skeptical senior reviewer", chat.ReceivedOptions[0]!.Instructions);
        Assert.Contains(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("Never execute untrusted SQL.") == true);
        Assert.Contains(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("+Query(raw);") == true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tool_round_cap_allows_format_repair_then_preserves_draft_failure_policy(bool strict)
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "code.cs" })),
            ScriptedChatClient.Text("malformed"),
            ScriptedChatClient.Text("still malformed"));
        using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            RunKind = strict ? RunKind.ReviewDraft : RunKind.Review,
            Repository = new() { RepoDir = _Repo },
            Validation = new() { AcceptedFindings = [new RichFinding
            {
                RuleId = "rule", DedupeKey = "key", Title = "claim", Severity = "high", Category = "bug",
                Description = "claim", Anchor = new("code.cs", 1, 1),
            }] },
        };
        var writer = new FakeAgentTraceWriter();
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat), traceWriter: writer),
            new() { Enabled = true, MaxToolRounds = 1 });

        var error = await Record.ExceptionAsync(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));

        if (strict) Assert.IsType<InvalidOperationException>(error);
        else Assert.Null(error);
        Assert.Equal(3, chat.Calls); // One tool turn, a final response, then the separate format-repair run.
        var trace = Assert.Single(writer.Traces);
        Assert.Equal(ctx.RunId, trace.RunId);
        Assert.Equal("VerifyFindings", trace.Stage);
        Assert.Equal(strict ? "ReviewDraft" : "Review", trace.RunKind);
        Assert.Equal("failed", trace.Outcome);
        Assert.Contains(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("Query(raw);") == true);
        Assert.Contains(chat.Received[2], m => m.Role == ChatRole.User && m.Text!.Contains("previous answer was not parseable"));
        if (strict) Assert.IsType<FormatException>(error!.InnerException);
        Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
        Assert.Equal("malformed-response", observation.VerificationReason);
    }

    [Fact]
    public async Task Tool_round_limit_counts_rounds_not_tools_and_resets_for_format_repair()
    {
        var tools = new (string Name, IDictionary<string, object?> Args)[]
        {
            ("ReadFile", new Dictionary<string, object?> { ["path"] = "code.cs" }),
            ("ReadContext", new Dictionary<string, object?> { ["name"] = "requirements" }),
        };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(tools), ScriptedChatClient.Text("malformed"),
            ScriptedChatClient.FunctionCalls(tools),
            ScriptedChatClient.Text("""[{"key":"key","verdict":"confirmed"}]"""));
        var context = new ContextStore();
        context.Put("requirements", "Never execute untrusted SQL.");
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat));

        var verdicts = await agent.RunVerificationAsync("verify key", context, _Repo,
            new() { MaxToolRounds = 1 }, null, null, null, TestContext.Current.CancellationToken);

        Assert.Equal(FindingsVerifierPrompt.IssueVerdict.Confirmed, verdicts["key"].Issue);
        Assert.Equal(4, chat.Calls); // One tool round plus a final request, independently for each invocation.
        foreach (var index in new[] { 1, 3 })
        {
            var results = chat.Received[index].SelectMany(m => m.Contents).OfType<FunctionResultContent>();
            Assert.Contains(results, r => r.Result?.ToString()?.Contains("Query(raw);") == true);
            Assert.Contains(results, r => r.Result?.ToString()?.Contains("Never execute untrusted SQL.") == true);
        }
        Assert.Contains(chat.Received[2], m => m.Role == ChatRole.User && m.Text!.Contains("previous answer was not parseable"));
    }

    [Fact]
    public async Task Transient_attempts_are_bounded_separately_from_tool_rounds()
    {
        var failure = new TimeoutException("transient transport failure");
        var chat = new ScriptedChatClient { ThrowOnResponse = failure };
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat));

        var error = await Assert.ThrowsAsync<TimeoutException>(() => agent.RunVerificationAsync("verify", new(), _Repo,
            new() { MaxToolRounds = 1 }, null, null, null, TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.Equal(3, chat.ResponseAttempts);
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reported_token_usage_above_compaction_threshold_does_not_fail_verification(bool strict)
    {
        const int tokenThreshold = 64_000;
        var response = ScriptedChatClient.Text("""[{"key":"key","verdict":"confirmed","reason":"code.cs:1 violates the requirement."}]""");
        response.Usage = new() { InputTokenCount = tokenThreshold, OutputTokenCount = 1, TotalTokenCount = tokenThreshold + 1 };
        var chat = new ScriptedChatClient(response);
        using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            RunKind = strict ? RunKind.ReviewDraft : RunKind.Review,
            Repository = new() { RepoDir = _Repo },
            Validation = new() { AcceptedFindings = [new RichFinding
            {
                RuleId = "rule", DedupeKey = "key", Title = "claim", Severity = "high", Category = "bug",
                Description = "claim", Anchor = new("code.cs", 1, 1),
            }] },
        };
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat),
            new() { CompactionTokenThreshold = tokenThreshold }), new() { Enabled = true, MaxToolRounds = 1 });

        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(1, chat.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(FindingVerificationStatus.Confirmed, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
    }
}

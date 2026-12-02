using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Core.Transcripts;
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
    [InlineData("tools")]
    [InlineData("tokens")]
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
            "requests" => request with { VerificationOptions = new() { MaxIterations = 0 } },
            "tools" => request with { VerificationOptions = new() { MaxToolCalls = 0 } },
            "tokens" => request with { VerificationOptions = new() { MaxTokens = 0 } },
            "writable" => request with { WritablePaths = new HashSet<string> { "code.cs" } },
            "threads" => request with { AllowedThreadIds = new HashSet<long> { 1 } },
            "iterations" => request with { MaxIterationsOverride = 2 },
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
    public async Task Iteration_cap_allows_format_repair_then_preserves_draft_failure_policy(bool strict)
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "code.cs" })),
            ScriptedChatClient.Text("malformed"),
            ScriptedChatClient.Text("still malformed"));
        var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
        using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            RunKind = strict ? RunKind.ReviewDraft : RunKind.Review, Transcript = capture,
            Repository = new() { RepoDir = _Repo },
            Validation = new() { AcceptedFindings = [new RichFinding
            {
                RuleId = "rule", DedupeKey = "key", Title = "claim", Severity = "high", Category = "bug",
                Description = "claim", Anchor = new("code.cs", 1, 1),
            }] },
        };
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true, MaxIterations = 1 });

        var error = await Record.ExceptionAsync(() => stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));

        if (strict) Assert.IsType<InvalidOperationException>(error);
        else Assert.Null(error);
        Assert.Equal(3, chat.Calls); // One tool turn, a final response, then the separate format-repair run.
        Assert.Contains(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("Query(raw);") == true);
        Assert.Contains(chat.Received[2], m => m.Role == ChatRole.User && m.Text!.Contains("previous answer was not parseable"));
        if (strict) Assert.IsType<FormatException>(error!.InnerException);
        Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
        Assert.Equal("malformed-response", observation.VerificationReason);
        var transcript = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        Assert.True(Assert.Single(transcript.Sessions).Incomplete);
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
        var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
        using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
        {
            RunKind = strict ? RunKind.ReviewDraft : RunKind.Review, Transcript = capture,
            Repository = new() { RepoDir = _Repo },
            Validation = new() { AcceptedFindings = [new RichFinding
            {
                RuleId = "rule", DedupeKey = "key", Title = "claim", Severity = "high", Category = "bug",
                Description = "claim", Anchor = new("code.cs", 1, 1),
            }] },
        };
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true, MaxIterations = 1, MaxTokens = tokenThreshold });

        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(1, chat.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(FindingVerificationStatus.Confirmed, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
        var transcript = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
        var session = Assert.Single(transcript.Sessions);
        Assert.False(session.Incomplete);
        Assert.Equal(tokenThreshold + 1L, session.Usage!.TotalTokens);
    }
}

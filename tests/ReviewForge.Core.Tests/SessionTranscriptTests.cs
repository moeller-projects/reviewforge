using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Transcripts;
using Xunit;

namespace ReviewForge.Core.Tests;

public class SessionTranscriptTests
{
    [Fact]
    public async Task Agent_construction_failure_retains_incomplete_pass_and_preserves_exception()
    {
        var failure = new InvalidOperationException("private provider setup failure");
        var factory = new ReviewForge.Testing.FakeChatClientFactory(new ReviewForge.Testing.ScriptedChatClient())
            { ThrowOnCreate = failure };
        var collector = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits());
        var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(factory);
        var now = DateTimeOffset.UtcNow;
        collector.Retain("ExecuteReasoning", "Review", "earlier", now, now, false,
            [new(ChatRole.User, "earlier pass")]);

        var observed = await Record.ExceptionAsync(() => agent.RunAsync(new("review", new(), new(),
            Path.GetTempPath(), ReviewForge.Core.Reasoning.ToolProfile.Review,
            Capture: new(collector, "ExecuteReasoning", "setup-failure")), TestContext.Current.CancellationToken));

        Assert.Same(failure, observed);
        var snapshot = collector.Snapshot(now, now.AddDays(7));
        Assert.Equal("partial", snapshot.State);
        Assert.Equal(2, snapshot.Sessions.Count);
        Assert.True(snapshot.Sessions.Single(s => s.Pass == "setup-failure").Incomplete);
        Assert.DoesNotContain("private provider setup failure", JsonSerializer.Serialize(snapshot));
    }

    [Fact]
    public async Task Native_run_captures_actual_tool_exchange_reasoning_and_separate_pass_sessions()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "A.cs"), "class A {}\n");
        try
        {
            var capture = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits());
            var script = new ReviewForge.Testing.ScriptedChatClient(
                new ChatResponse(new ChatMessage(ChatRole.Assistant, [new TextReasoningContent("inspect") { ProtectedData = "private" },
                    new FunctionCallContent("read", "ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" })])),
                ReviewForge.Testing.ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "done" })));
            var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(new ReviewForge.Testing.FakeChatClientFactory(script));
            await agent.RunAsync(new("review", new(), new(), repo, ReviewForge.Core.Reasoning.ToolProfile.Review,
                Capture: new(capture, "ExecuteReasoning", "main")), TestContext.Current.CancellationToken);
            script.ThrowOnResponse = new InvalidOperationException("private exception");
            await Assert.ThrowsAsync<InvalidOperationException>(() => agent.RunAsync(new("failed", new(), new(), repo,
                ReviewForge.Core.Reasoning.ToolProfile.Review, Capture: new(capture, "ExecuteReasoning", "failure")), TestContext.Current.CancellationToken));
            var snapshot = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7));
            Assert.Equal(2, snapshot.Sessions.Count);
            Assert.True(snapshot.Incomplete);
            Assert.Contains(snapshot.Messages, m => m.Kind == "tool-call" && m.CallId == "read");
            Assert.Contains(snapshot.Messages, m => m.Kind == "tool-result" && m.CallId == "read" && m.Text!.Contains("class A"));
            Assert.Contains(snapshot.Messages, m => m.Kind == "provider-exposed-reasoning" && m.Text == "inspect");
            Assert.Contains(snapshot.Messages, m => m.Origin == "application-task-done-guard");
            Assert.DoesNotContain("private", JsonSerializer.Serialize(snapshot));
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    public async Task Parallel_runs_and_profiles_do_not_share_sessions_or_limits()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(new ReviewForge.Testing.FakeChatClientFactory(
                new ReviewForge.Testing.ScriptedChatClient()));
            var first = new RunTranscriptCollector(Guid.NewGuid(), new(MaxMessages: 1));
            var second = new RunTranscriptCollector(Guid.NewGuid(), new());
            await Task.WhenAll(
                agent.RunTriageAsync("first-only", new(), new(), repo, null, null, null, new HashSet<long>(),
                    TestContext.Current.CancellationToken, new(first, "triage-comments", "batch-1")),
                agent.RunWithEditToolsAsync("second-only", new(), new(), repo, new HashSet<string> { "A.cs" }, 2,
                    TestContext.Current.CancellationToken, new(second, "apply-fixes", "fix-1")));
            var a = first.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            var b = second.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            Assert.NotEqual(a.RunId, b.RunId);
            Assert.NotEqual(Assert.Single(a.Sessions).SessionId, Assert.Single(b.Sessions).SessionId);
            Assert.DoesNotContain(a.Messages, m => m.Text!.Contains("second-only"));
            Assert.DoesNotContain(b.Messages, m => m.Text!.Contains("first-only"));
            Assert.True(a.Truncated);
            Assert.False(b.Truncated);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    public async Task Parallel_passes_in_one_run_keep_independent_session_histories()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(new ReviewForge.Testing.FakeChatClientFactory(new ReviewForge.Testing.ScriptedChatClient()));
            var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
            await Task.WhenAll(Enumerable.Range(1, 4).Select(i => agent.RunWithEditToolsAsync($"parallel-pass-{i}", new(), new(), repo,
                new HashSet<string> { $"{i}.cs" }, 2, TestContext.Current.CancellationToken, new(capture, "apply-fixes", $"fix-{i}"))));
            var snapshot = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            Assert.Equal(4, snapshot.Sessions.Count);
            Assert.Equal(snapshot.Messages.Count, snapshot.Messages.Select(m => m.Sequence).Distinct().Count());
            foreach (var session in snapshot.Sessions)
            {
                var prompt = Assert.Single(snapshot.Messages, m => m.SessionId == session.SessionId && m.Role == "user");
                Assert.Equal("parallel-pass-" + session.Pass[4..], prompt.Text);
            }
        }
        finally { Directory.Delete(repo, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_cancelled_fix_pass_remains_attached_and_preserves_failure(bool cancel)
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        try
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            Exception failure = cancel ? new OperationCanceledException(cancellation.Token) : new InvalidOperationException("private failure");
            var chat = new ReviewForge.Testing.ScriptedChatClient(
                ReviewForge.Testing.ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" })))
                { ThrowOnResponse = failure, ThrowOnResponseAfterCalls = 1, CancelOnResponseFailure = cancel ? cancellation : null };
            var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(new ReviewForge.Testing.FakeChatClientFactory(chat));
            var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
            var observed = await Record.ExceptionAsync(() => agent.RunWithEditToolsAsync("partial pass", new(), new(), repo,
                new HashSet<string> { "A.cs" }, 2, cancellation.Token, new(capture, "apply-fixes", "fix-1")));
            Assert.Same(failure, observed);
            Assert.Equal(cancel, cancellation.IsCancellationRequested);
            var snapshot = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            Assert.True(Assert.Single(snapshot.Sessions).Incomplete);
            Assert.Equal("partial", snapshot.State);
            Assert.Contains(snapshot.Messages, m => m.Kind == "tool-call" && m.ToolName == "ReadFile");
            Assert.DoesNotContain("private failure", JsonSerializer.Serialize(snapshot));
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    public async Task Cancellation_before_session_run_still_attaches_an_incomplete_pass()
    {
        var repo = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repo);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
            var chat = new ReviewForge.Testing.ScriptedChatClient { ThrowOnResponse = new OperationCanceledException(cancelled.Token) };
            var agent = new ReviewForge.Core.Reasoning.NativeReviewAgent(new ReviewForge.Testing.FakeChatClientFactory(chat));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => agent.RunWithEditToolsAsync("cancelled pass", new(), new(), repo,
                new HashSet<string> { "A.cs" }, 2, cancelled.Token, new(capture, "apply-fixes", "fix-1")));
            var snapshot = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1));
            Assert.Equal("partial", snapshot.State);
            Assert.True(Assert.Single(snapshot.Sessions).Incomplete);
        }
        finally { Directory.Delete(repo, true); }
    }

    [Fact]
    public void Projection_failure_is_visible_and_does_not_leave_a_complete_snapshot()
    {
        static IEnumerable<ChatMessage> BrokenHistory()
        {
            yield return new(ChatRole.User, "observed");
            throw new InvalidOperationException("projection failed");
        }
        var capture = new RunTranscriptCollector(Guid.NewGuid(), new());
        Assert.Throws<InvalidOperationException>(() => capture.Retain("s", "p", "1", DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow, true, BrokenHistory()));
        Assert.True(capture.CaptureFailed);
        Assert.True(capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow).Incomplete);
    }

    [Fact]
    public void Projects_only_typed_content_redacts_and_attributes_guard()
    {
        var capture = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits());
        capture.Retain("ExecuteReasoning", "Review", "main", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false,
        [new(ChatRole.User, "Authorization: Bearer secret-value"),
         new(ChatRole.Assistant, [new TextReasoningContent("readable") { ProtectedData = "never-store" },
             new FunctionCallContent("call", "ReadFile", new Dictionary<string, object?> { ["token"] = "secret-value", ["path"] = "A.cs" })]),
         new(ChatRole.Tool, [new FunctionResultContent("call", new object())]),
         new(ChatRole.Assistant, [new AIContent { RawRepresentation = "raw-secret", AdditionalProperties = new() { ["secret"] = "bag-secret" } }]),
         new(ChatRole.Assistant, [new TextContent("Review already marked as done.") { AdditionalProperties = new() { ["reviewforge.task-done-guard"] = true } }])]);
        var snapshot = capture.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7));
        var json = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("secret-value", json);
        Assert.DoesNotContain("never-store", json);
        Assert.DoesNotContain("raw-secret", json);
        Assert.DoesNotContain("bag-secret", json);
        Assert.Contains("readable", json);
        Assert.Contains(snapshot.Messages, m => m.Kind == "tool-call" && m.CallId == "call");
        Assert.Contains(snapshot.Messages, m => m.Kind == "unsupported" && m.Text == "[unsupported tool result]");
        Assert.Contains(snapshot.Messages, m => m.Origin == "application-task-done-guard");
        Assert.Equal("main", Assert.Single(snapshot.Sessions).Pass);
    }

    [Theory]
    [InlineData("\"Authorization\": \"Basic c2VjcmV0\"", "c2VjcmV0")]
    [InlineData("Cookie: session=private-cookie", "private-cookie")]
    [InlineData("api key sk-test_secret_value", "sk-test_secret_value")]
    public void Known_credentials_are_redacted_in_plain_message_text(string input, string secret)
    {
        var projected = TranscriptProjection.Project("user", new TextContent(input), Guid.NewGuid());
        Assert.DoesNotContain(secret, projected.Text);
    }

    [Fact]
    public void Typed_json_is_allowlisted_and_unknown_objects_never_run_serialization_or_ToString()
    {
        using var json = JsonDocument.Parse("{\"password\":\"hidden\",\"values\":[true,false,null,1.25,\"visible\"]}");
        object?[] values = [null, true, (byte)1, (short)2, 3, 4L, 5m, 1f, 2d, double.NaN, json.RootElement,
            new Dictionary<string, object?> { ["Authorization"] = "hidden", ["unknown"] = new object(), ["text"] = "ok" }];
        var message = TranscriptProjection.Project("tool", new FunctionResultContent("id", values), Guid.NewGuid());
        Assert.Equal("tool-result", message.Kind);
        Assert.DoesNotContain("hidden", message.Text);
        Assert.Contains("unsupported value", message.Text);
        // Tool projections are JSON-safe typed observations, not serialized SDK envelopes.
        using var projected = JsonDocument.Parse(message.Text!);
        Assert.Equal(JsonValueKind.Array, projected.RootElement.ValueKind);
        var exception = TranscriptProjection.Project("tool", new FunctionResultContent("id", "sensitive")
            { Exception = new InvalidOperationException("never serialize me") }, Guid.NewGuid());
        Assert.Equal("[tool result exception omitted]", exception.Text);
        Assert.Equal("unsupported", TranscriptProjection.Project("custom", new DataContent(new byte[] { 1 }, "application/octet-stream"), Guid.NewGuid()).Kind);
        Assert.Equal("unknown", TranscriptProjection.Project("custom", new TextContent("x"), Guid.NewGuid()).Role);
    }

    [Fact]
    public void Json_depth_nodes_and_unicode_content_are_bounded_with_explicit_truncation()
    {
        var recursive = new Dictionary<string, object?>();
        recursive["self"] = recursive;
        var message = TranscriptProjection.Project("tool", new FunctionResultContent("id", recursive), Guid.NewGuid());
        Assert.True(message.Truncated);
        var many = Enumerable.Range(0, 1000).Select(i => (object?)i).ToArray();
        Assert.True(TranscriptProjection.Project("tool", new FunctionResultContent("id", many), Guid.NewGuid()).Truncated);
        Assert.Equal("😀", TranscriptProjection.Bound("😀😀", 5));
        Assert.Equal("", TranscriptProjection.Bound("😀", 0));
        Assert.Equal("[redacted]", TranscriptProjection.Redact("-----BEGIN PRIVATE KEY-----abc-----END PRIVATE KEY-----"));
    }

    [Fact]
    public void Empty_and_failed_passes_are_discoverable_alongside_message_bearing_passes_with_bounded_session_metadata()
    {
        var now = DateTimeOffset.UtcNow;
        var capture = new RunTranscriptCollector(Guid.NewGuid(), new(MaxSessions: 2));
        capture.Retain("s", "p", "empty", now, now, true, []);
        capture.Retain("s", "p", "populated", now, now, false, [new(ChatRole.User, "observed")]);
        capture.Retain("s", "p", "over-limit", now, now, true, []);
        var snapshot = capture.Snapshot(now, now.AddDays(1));
        var page = TranscriptPages.Create(snapshot, snapshot.Messages, null);
        Assert.Equal(new[] { "empty", "populated" }, page.Sessions.Select(s => s.Pass));
        Assert.Equal("truncated", page.State);
        Assert.True(page.Incomplete);
        Assert.Equal(2, page.Sessions.Count);
    }

    [Fact]
    public void Capture_states_do_not_claim_lossless_or_private_reasoning()
    {
        var now = DateTimeOffset.UtcNow;
        var collector = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits());
        Assert.Equal("no-agent-session", collector.Snapshot(now, now).State);
        collector.Retain("stage", "profile", "pass", now, now, false, []);
        Assert.Equal("empty", collector.Snapshot(now, now).State);
        collector.Retain("stage", "profile", "failed", now, now, true, []);
        Assert.Equal("partial", collector.Snapshot(now, now).State);
        var coverage = TranscriptPages.Create(collector.Snapshot(now, now), [], null).Coverage;
        Assert.Contains("failures may omit", coverage);
        Assert.Contains("resolve triage and fix", coverage);
        Assert.Contains("author-commanded fix", coverage);
        Assert.Contains("direct finding-verifier exchanges", coverage);
        Assert.Contains("chat-option instructions excluded", coverage);
        Assert.DoesNotContain("main-review session only", coverage);
        var limited = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits(MaxMessages: 1));
        limited.Retain("s", "p", "1", now, now, false, []);
        limited.Retain("s", "p", "2", now, now, false, []);
        Assert.Equal("truncated", limited.Snapshot(now, now).State);
    }

    [Fact]
    public void Matching_provider_text_is_not_attributed_to_application_guard()
    {
        var message = TranscriptProjection.Project("assistant", new TextContent("Review already marked as done."), Guid.NewGuid());
        Assert.Equal("framework-history", message.Origin);
    }

    [Fact]
    public void Disabled_is_content_free_and_limits_are_shared_by_sessions()
    {
        var disabled = new RunTranscriptCollector(Guid.NewGuid(), null);
        disabled.Retain("s", "p", "a", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false, [new(ChatRole.User, "hidden")]);
        Assert.Empty(disabled.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow).Messages);
        var bounded = new RunTranscriptCollector(Guid.NewGuid(), new TranscriptLimits(MaxMessages: 1, MaxRunBytes: 4096, MaxContentBytes: 32));
        for (var i = 0; i < 2; i++) bounded.Retain("s", "p", i.ToString(), DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false,
            [new(ChatRole.User, new string('x', 100))]);
        var snapshot = bounded.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7));
        Assert.Single(snapshot.Messages);
        Assert.True(snapshot.Truncated);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(snapshot.Messages[0].Text!) <= 32);
    }
}

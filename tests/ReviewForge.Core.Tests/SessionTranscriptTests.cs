using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Transcripts;
using Xunit;

namespace ReviewForge.Core.Tests;

public class SessionTranscriptTests
{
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
        Assert.Contains("instructions and direct verifier calls excluded", coverage);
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

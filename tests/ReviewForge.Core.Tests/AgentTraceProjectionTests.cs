using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class AgentTraceProjectionTests
{
    private static AgentTrace Project(ChatMessage first, ChatMessage? second = null) => AgentTraceProjection.Create(
        new(Guid.NewGuid(), RunKind.Review, AgentTraceStage.ExecuteReasoning), Guid.NewGuid(), ToolProfile.Review,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentTraceOutcome.Returned,
        second is null ? [first] : [first, second], TestContext.Current.CancellationToken);

    [Fact]
    public void Exports_readable_parts_and_tool_ids_without_opaque_or_arbitrary_state()
    {
        var trace = Project(new(ChatRole.Assistant,
        [
            new TextContent("visible"),
            new TextReasoningContent("readable summary") { ProtectedData = "private-opaque" },
            new FunctionCallContent("call-1", "ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" }),
            new FunctionResultContent("call-1", "source result"),
            new FunctionResultContent("call-2", new UnsafeValue()),
        ]));
        var parts = Assert.Single(trace.Messages).Contents;
        Assert.Equal(["text", "reasoning-summary", "tool-call", "tool-result", "tool-result"], parts.Select(p => p.Kind));
        Assert.Equal("call-1", parts[2].CallId);
        Assert.Contains("A.cs", parts[2].Text);
        Assert.Contains("source result", parts[3].Text);
        Assert.Contains("unsupported", parts[4].Text);
        var json = JsonSerializer.Serialize(trace);
        Assert.DoesNotContain("private-opaque", json);
        Assert.DoesNotContain("unsafe-property", json);
    }

    [Fact]
    public void Redacts_sensitive_keys_and_obvious_credentials_without_serializing_unknown_objects()
    {
        var trace = Project(new(ChatRole.Assistant,
        [
            new TextContent("Authorization: Bearer private-token\napi_key=private-key sk-abcdefghijklmnopqrstuv"),
            new FunctionCallContent("id", "ReadFile", new Dictionary<string, object?>
            {
                ["password"] = "hidden-password", ["nested"] = new Dictionary<string, object?> { ["access_token"] = "hidden-access" },
                ["safe"] = new[] { "visible" },
            }),
        ]));
        var json = JsonSerializer.Serialize(trace);
        foreach (var secret in new[] { "private-token", "private-key", "sk-abcdefghijklmnopqrstuv", "hidden-password", "hidden-access" })
            Assert.DoesNotContain(secret, json);
        Assert.Contains("visible", json);
        Assert.True(trace.RedactionsApplied);
    }

    [Fact]
    public void Bounds_strings_parts_and_depth_and_marks_incomplete_coverage()
    {
        var huge = new string('x', 100_000) + "\ud83d\ude00";
        var nested = JsonSerializer.Deserialize<JsonElement>("{\"a\":{\"b\":{\"c\":{\"d\":{\"e\":{\"f\":{\"g\":{\"h\":{\"i\":1}}}}}}}}}");
        var trace = Project(new(ChatRole.Assistant,
            [new TextContent(huge), new FunctionResultContent("id", nested)]));
        Assert.True(trace.Truncated);
        Assert.True(trace.OmittedContentCount > 0);
        Assert.True(trace.Messages[0].Contents[0].Text.Length < huge.Length);
        Assert.Contains("truncated", trace.Messages[0].Contents[1].Text);
    }

    [Fact]
    public void Accepts_json_primitives_arrays_and_known_tool_string_results()
    {
        var value = JsonSerializer.Deserialize<JsonElement>("{\"path\":\"A.cs\",\"line\":2,\"ok\":true,\"none\":null,\"items\":[1,2.5,false]}");
        var trace = Project(new(ChatRole.Tool, [new FunctionResultContent("id", value)]));
        using var json = JsonDocument.Parse(trace.Messages[0].Contents[0].Text);
        Assert.Equal(2, json.RootElement.GetProperty("line").GetInt32());
        Assert.True(json.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public void Cancelled_projection_does_not_visit_history()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => AgentTraceProjection.Create(
            new(Guid.NewGuid(), RunKind.Review, AgentTraceStage.ExecuteReasoning), Guid.NewGuid(), ToolProfile.Review,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, AgentTraceOutcome.Cancelled, [], cts.Token));
    }

    [Fact]
    public void Supports_safe_dictionary_and_array_values_and_omits_nonfinite_or_unsupported_content()
    {
        object?[] values = [null, "plain", true, (byte)1, (sbyte)-1, (short)2, (ushort)3, 4, 5u, 6L, 7ul,
            8m, 1.5f, 2.5d, float.NaN, double.PositiveInfinity, new UnsafeValue()];
        var trace = Project(new(ChatRole.User, [new FunctionResultContent("id", new Dictionary<string, object?>
        {
            ["values"] = values, ["list"] = new List<object?> { false, 12 },
            ["protected_data"] = "opaque-secret", ["raw_representation"] = "raw-secret",
            [new string('k', 300)] = "huge-key-secret",
        }), new UsageContent(new())]));
        var text = JsonSerializer.Serialize(trace);
        Assert.DoesNotContain("opaque-secret", text);
        Assert.DoesNotContain("raw-secret", text);
        Assert.DoesNotContain("huge-key-secret", text);
        Assert.Contains("plain", text);
        Assert.Contains("unsupported", text);
        Assert.True(trace.Truncated);
        Assert.Equal("unsupported", trace.Messages[0].Contents[1].Kind);
    }

    [Fact]
    public void Global_limits_stop_enumerating_unbounded_history()
    {
        static IEnumerable<ChatMessage> History()
        {
            for (var i = 0; i < 10_000; i++) yield return new(ChatRole.User, "bounded");
            throw new InvalidOperationException("must never enumerate the entire history");
        }
        var trace = AgentTraceProjection.Create(new(Guid.NewGuid(), RunKind.Review, AgentTraceStage.ExecuteReasoning),
            Guid.NewGuid(), ToolProfile.Review, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            AgentTraceOutcome.Returned, History(), CancellationToken.None);
        Assert.Equal(256, trace.Messages.Count);
        Assert.True(trace.Truncated);
    }

    [Fact]
    public void Caps_large_collections_and_json_members_without_cloning_their_remainder()
    {
        var data = Enumerable.Range(0, 100).ToDictionary(i => "key" + i, i => (object?)i);
        var large = Enumerable.Repeat<object?>("item", 100).ToArray();
        var json = JsonSerializer.SerializeToElement(new { items = large, map = data });
        var trace = Project(new(ChatRole.Tool, [new FunctionResultContent("one", data), new FunctionResultContent("two", large),
            new FunctionResultContent("three", json), new FunctionResultContent("four", default(JsonElement))]));
        Assert.True(trace.Truncated);
        Assert.True(trace.OmittedContentCount >= 4);
        Assert.DoesNotContain("key99", JsonSerializer.Serialize(trace));
    }

    [Fact]
    public void Parts_character_and_node_budgets_leave_explicit_truncation()
    {
        var manyParts = Project(new(ChatRole.User, Enumerable.Range(0, 1100).Select(_ => (AIContent)new TextContent("x")).ToList()));
        Assert.Equal(1024, Assert.Single(manyParts.Messages).Contents.Count);
        Assert.True(manyParts.Truncated);
        var characters = Project(new(ChatRole.User, Enumerable.Range(0, 100)
            .Select(_ => (AIContent)new TextContent(new string('x', 20_000))).ToList()));
        Assert.True(Assert.Single(characters.Messages).Contents.Count < 100);
        Assert.True(characters.Truncated);
        var values = Enumerable.Range(0, 64).ToDictionary(i => "key" + i, _ => (object?)Enumerable.Repeat<object?>(1, 64).ToArray());
        var nodes = Project(new(ChatRole.Tool, [new FunctionResultContent("id", values)]));
        Assert.True(nodes.Truncated);
        Assert.True(nodes.OmittedContentCount > 0);
    }

    [Fact]
    public void Json_numbers_outside_decimal_range_are_bounded_or_marked_unsupported()
    {
        var trace = Project(new(ChatRole.Tool,
            [new FunctionResultContent("large", JsonSerializer.Deserialize<JsonElement>("1e100")),
             new FunctionResultContent("infinite", JsonSerializer.Deserialize<JsonElement>("1e9999"))]));
        Assert.Contains("100", trace.Messages[0].Contents[0].Text);
        Assert.Contains("unsupported", trace.Messages[0].Contents[1].Text);
    }

    [Fact]
    public void Surrogate_boundary_and_role_projection_are_safe()
    {
        var trace = Project(new(ChatRole.System, new string('x', 16_383) + "😀tail"),
            new(new ChatRole("untrusted-role"), "safe"));
        Assert.EndsWith("[truncated]", trace.Messages[0].Contents[0].Text);
        Assert.DoesNotContain("\\ud83d", trace.Messages[0].Contents[0].Text);
        Assert.Equal("system", trace.Messages[0].Role);
        Assert.Equal("unsupported", trace.Messages[1].Role);
    }

    private sealed class UnsafeValue
    {
        public string Secret => throw new InvalidOperationException("unsafe-property");
        public override string ToString() => throw new InvalidOperationException("unsafe-property");
    }
}

using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Transcripts;
using Xunit;

namespace ReviewForge.Core.Tests;

public class TranscriptAppendTests
{
    private static TranscriptSnapshot Capture(Guid id, TranscriptLimits limits, string text = "content")
    {
        var collector = new RunTranscriptCollector(id, limits);
        var now = DateTimeOffset.UtcNow;
        collector.Retain("compare", "Review", "main", now, now, false, [new(ChatRole.User, text)]);
        return collector.Snapshot(now, now.AddDays(7));
    }

    [Theory]
    [InlineData(1, 10000, 10)]
    [InlineData(100, 1100, 1000)]
    [InlineData(100, 10000, 1)]
    public void Append_enforces_combined_message_byte_and_session_limits(int messages, int bytes, int sessions)
    {
        var limits = new TranscriptLimits(messages, bytes, 1000, sessions);
        var original = Capture(Guid.NewGuid(), limits);
        var addition = Capture(original.RunId, new());
        var merged = TranscriptAppend.Merge(original, addition, DateTimeOffset.UtcNow);
        Assert.Equal(original.Sessions[0], merged.Sessions[0]);
        Assert.Equal(original.Messages[0], merged.Messages[0]);
        Assert.True(merged.Truncated);
        Assert.True(merged.Messages.Count <= messages);
        Assert.True(merged.Sessions.Count <= sessions);
        Assert.True(JsonSerializer.SerializeToUtf8Bytes(merged).Length <= bytes);
    }

    [Fact]
    public void Append_ignores_disabled_expired_and_unavailable_policy_and_rejects_other_run()
    {
        var original = Capture(Guid.NewGuid(), new());
        var addition = Capture(original.RunId, new());
        var now = DateTimeOffset.UtcNow;
        foreach (var state in new[] { "disabled", "expired", "legacy-not-recorded" })
        {
            var blocked = original with { State = state };
            Assert.Same(blocked, TranscriptAppend.Merge(blocked, addition, now));
            Assert.Same(original, TranscriptAppend.Merge(original, addition with { State = state }, now));
        }
        Assert.Same(original, TranscriptAppend.Merge(original, addition with { ExpiresAt = now }, now));
        Assert.Same(original, TranscriptAppend.Merge(original, addition with { State = "disabled" }, now));
        Assert.Throws<ArgumentException>(() => TranscriptAppend.Merge(original, addition with { RunId = Guid.NewGuid() }, now));
    }
}

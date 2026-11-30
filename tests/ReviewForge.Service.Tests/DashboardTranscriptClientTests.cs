using System.Text.Json;
using Bunit;
using ReviewForge.Core.Transcripts;
using Xunit;
using TestContext = Xunit.TestContext;

namespace ReviewForge.Service.Tests;

public sealed class DashboardTranscriptClientTests
{
    [Fact]
    public async Task Typed_transcript_query_validates_bounds_and_preserves_safe_outcomes()
    {
        await using var c = new BunitContext(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        var id = Guid.NewGuid(); var page = new TranscriptPage("disabled", id, [], []);
        send.SetResult(new(200, JsonSerializer.SerializeToElement(page, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
        await using var client = new DashboardBrowserClient(c.JSInterop.JSRuntime);
        var result = await client.GetTranscriptAsync(id, 7, 50, TestContext.Current.CancellationToken);
        Assert.Equal(BrowserOutcome.Ok, result.Outcome); Assert.Equal("disabled", result.Value!.State);
        Assert.Equal($"/reviews/{id:D}/transcript?after=7&count=50", Assert.Single(http.Invocations["send"]).Arguments[2]);
        await Assert.ThrowsAsync<ArgumentException>(() => client.GetTranscriptAsync(Guid.Empty, ct: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetTranscriptAsync(id, -1, ct: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetTranscriptAsync(id, count: 0, ct: TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.GetTranscriptAsync(id, count: 101, ct: TestContext.Current.CancellationToken));
        Assert.Single(http.Invocations["send"]);
        foreach (var (status, outcome) in new[] { (401, BrowserOutcome.Unauthenticated), (403, BrowserOutcome.Forbidden), (404, BrowserOutcome.NotFound), (503, BrowserOutcome.Unavailable) })
        {
            send.SetResult(new(status, JsonSerializer.SerializeToElement(page)));
            var failure = await client.GetTranscriptAsync(id, ct: TestContext.Current.CancellationToken);
            Assert.Equal(outcome, failure.Outcome); Assert.Null(failure.Value);
        }
        http.SetupVoid("abort", _ => true).SetVoidResult(); send.SetException(new OperationCanceledException());
        Assert.Equal(BrowserOutcome.Cancelled, (await client.GetTranscriptAsync(id, ct: TestContext.Current.CancellationToken)).Outcome);
        Assert.Single(http.Invocations["abort"]);
    }

    [Fact]
    public async Task Mismatched_malformed_or_nonadvancing_pages_are_rejected_without_content()
    {
        await using var c = new BunitContext(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        await using var client = new DashboardBrowserClient(c.JSInterop.JSRuntime); var id = Guid.NewGuid();
        var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var valid = new TranscriptPage("available", id, [new(session, "stage", "profile", "pass", now, now, false)], [new(1, session, "user", "text", "text")]);
        foreach (var page in new[] { valid with { RunId = Guid.NewGuid() }, valid with { NextSequence = 0 },
            valid with { Sessions = null! }, valid with { Messages = null! }, valid with { SchemaVersion = 99 },
            valid with { Messages = [new(1, Guid.NewGuid(), "user", "text", "text")] },
            valid with { Messages = [new(0, session, "user", "text", "text")] },
            valid with { State = "" }, valid with { Sessions = [null!] },
            valid with { Sessions = [valid.Sessions[0] with { SessionId = Guid.Empty }] },
            valid with { Sessions = [valid.Sessions[0], valid.Sessions[0]] },
            valid with { Sessions = Enumerable.Repeat(valid.Sessions[0], 101).ToArray() },
            valid with { Messages = [null!] }, valid with { Messages = [valid.Messages[0], valid.Messages[0]] },
            valid with { Messages = Enumerable.Repeat(valid.Messages[0], 51).ToArray() },
            valid with { NextSequence = 2 }, valid with { Messages = [], NextSequence = 1 } })
        {
            send.SetResult(new(200, JsonSerializer.SerializeToElement(page, new JsonSerializerOptions(JsonSerializerDefaults.Web))));
            var result = await client.GetTranscriptAsync(id, ct: TestContext.Current.CancellationToken);
            Assert.Equal(BrowserOutcome.NetworkError, result.Outcome); Assert.Null(result.Value);
        }
        send.SetResult(new(200, null));
        Assert.Equal(BrowserOutcome.NetworkError, (await client.GetTranscriptAsync(id, ct: TestContext.Current.CancellationToken)).Outcome);
    }
}

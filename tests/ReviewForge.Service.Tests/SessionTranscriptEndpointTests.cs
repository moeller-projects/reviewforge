using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Transcripts;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public class SessionTranscriptEndpointTests
{
    [Theory]
    [InlineData(205, 0)]
    [InlineData(10, 512 * 1024)]
    public async Task Download_streams_bounded_pages_and_matches_paged_read_without_status_content(int messageCount, int payloadBytes)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var tracker = factory.Services.GetRequiredService<RunTracker>();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var collector = new RunTranscriptCollector(id, new());
        collector.Retain("apply-fixes", "Fix", "fix-1", now, now, false,
            Enumerable.Range(0, messageCount).Select(i => new Microsoft.Extensions.AI.ChatMessage(Microsoft.Extensions.AI.ChatRole.User, $"private-fixture-{i}" + new string('\0', payloadBytes))));
        await factory.Store.FinalizeTranscriptAsync(collector.Snapshot(now, now.AddDays(7)), TestContext.Current.CancellationToken);
        tracker.Set(id, new("o", "p", "r", 1), RunState.Completed);
        using var response = await client.GetAsync($"/reviews/{id}/transcript/download", HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType!.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Contains(id.ToString("D"), response.Content.Headers.ContentDisposition!.FileName);
        using var export = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var pages = export.RootElement.GetProperty("pages").EnumerateArray().ToArray();
        Assert.True(pages.Length >= 3);
        Assert.All(pages, page => Assert.True(System.Text.Encoding.UTF8.GetByteCount(page.GetRawText()) <= TranscriptPages.MaxPageBytes));
        var messages = pages.SelectMany(p => p.GetProperty("messages").EnumerateArray()).ToArray();
        Assert.Equal(messageCount, messages.Length);
        Assert.Equal(Enumerable.Range(1, messageCount).Select(i => (long)i), messages.Select(m => m.GetProperty("sequence").GetInt64()));
        Assert.DoesNotContain("private-fixture", await client.GetStringAsync($"/reviews/{id}", TestContext.Current.CancellationToken));
        client.DefaultRequestHeaders.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/reviews/{id}/transcript/download", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData(RunState.Running, "not-yet-available")]
    [InlineData(RunState.Queued, "not-yet-available")]
    [InlineData(RunState.Skipped, "skipped-not-recorded")]
    [InlineData(RunState.Completed, "expired")]
    public async Task Download_never_reads_active_skipped_or_expired_content(RunState state, string expected)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        factory.Services.GetRequiredService<RunTracker>().Set(id, new("o", "p", "r", 1), state);
        var now = DateTimeOffset.UtcNow;
        var collector = new RunTranscriptCollector(id, new());
        collector.Retain("s", "p", "1", now, now, false, [new(Microsoft.Extensions.AI.ChatRole.User, "must-not-export")]);
        await factory.Store.FinalizeTranscriptAsync(collector.Snapshot(now.AddDays(-8), now.AddDays(-1)), TestContext.Current.CancellationToken);
        factory.Store.ThrowOnTranscriptRead = state != RunState.Completed;
        using var document = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/reviews/{id}/transcript/download", TestContext.Current.CancellationToken));
        var page = document.RootElement.GetProperty("pages")[0];
        Assert.Equal(expected, page.GetProperty("state").GetString());
        Assert.Empty(page.GetProperty("messages").EnumerateArray());
        Assert.DoesNotContain("must-not-export", document.RootElement.GetRawText());
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("no-agent-session")]
    [InlineData("legacy-not-recorded")]
    public async Task Download_reports_content_free_terminal_states(string expected)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        factory.Services.GetRequiredService<RunTracker>().Set(id, new("o", "p", "r", 1), RunState.Failed);
        if (expected != "legacy-not-recorded")
        {
            var collector = new RunTranscriptCollector(id, expected == "disabled" ? null : new TranscriptLimits());
            await factory.Store.FinalizeTranscriptAsync(collector.Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(1)), TestContext.Current.CancellationToken);
        }
        using var document = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/reviews/{id}/transcript/download", TestContext.Current.CancellationToken));
        Assert.Equal(expected, document.RootElement.GetProperty("pages")[0].GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/transcript/download", TestContext.Current.CancellationToken)).StatusCode);
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Transcript_is_authenticated_terminal_only_with_disabled_and_skipped_states(RunKind kind)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var tracker = factory.Services.GetRequiredService<RunTracker>();
        var id = Guid.NewGuid();
        var key = new PrKey("o", "p", "r", 1);
        var path = $"/reviews/{id}/transcript";
        tracker.Set(id, key, RunState.Running, kind: kind);
        factory.Store.ThrowOnTranscriptRead = true;
        Assert.Equal("not-yet-available", (await client.GetFromJsonAsync<TranscriptPage>(path, TestContext.Current.CancellationToken))!.State);
        factory.Store.ThrowOnTranscriptRead = false;
        await factory.Services.GetRequiredService<ISessionTranscriptStore>().FinalizeTranscriptAsync(
            new RunTranscriptCollector(id, null).Snapshot(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(7)), TestContext.Current.CancellationToken);
        tracker.Set(id, key, RunState.Completed, kind: kind);
        using var terminal = await client.GetAsync(path, TestContext.Current.CancellationToken);
        Assert.True(terminal.Headers.CacheControl?.NoStore);
        Assert.Equal("disabled", (await terminal.Content.ReadFromJsonAsync<TranscriptPage>(TestContext.Current.CancellationToken))!.State);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(path + "?count=101", TestContext.Current.CancellationToken)).StatusCode);
        var skipped = Guid.NewGuid();
        tracker.Set(skipped, key, RunState.Skipped, kind: kind);
        Assert.Equal("skipped-not-recorded", (await client.GetFromJsonAsync<TranscriptPage>($"/reviews/{skipped}/transcript", TestContext.Current.CancellationToken))!.State);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/transcript", TestContext.Current.CancellationToken)).StatusCode);
        client.DefaultRequestHeaders.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path, TestContext.Current.CancellationToken)).StatusCode);
    }
}

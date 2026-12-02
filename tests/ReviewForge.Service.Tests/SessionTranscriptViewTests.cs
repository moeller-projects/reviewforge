using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Transcripts;
using ReviewForge.Service.Components.Dashboard;
using Xunit;
using TestContext = Xunit.TestContext;

namespace ReviewForge.Service.Tests;

public sealed class SessionTranscriptViewTests
{
    private static RunStatus Status(Guid id, RunState state = RunState.Completed) =>
        new(id, new("o", "p", "r", 1), state, null, DateTimeOffset.UtcNow);
    private static TranscriptPage Page(Guid id, string state = "available", long sequence = 1, long? next = null)
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        return new(state, id,
            [new(a, "ExecuteReasoning", "review", "main", now, now, false), new(b, "ApplyFixes", "fix", "fix-2", now, now, true)],
            [new(sequence, a, "assistant", "text", "<script>alert('x')</script>"),
             new(sequence + 1, b, "assistant", "tool-call", "{\"html\":\"<img src=x onerror=alert(1)>\"}", "call-1", "EditFile"),
             new(sequence + 2, b, "tool", "tool-result", "<b>result</b>", "call-1"),
             new(sequence + 3, b, "assistant", "provider-exposed-reasoning", "<i>reasoning</i>"),
             new(sequence + 4, b, "assistant", "text", "guard", Origin: "application-task-done-guard")], next, true, true);
    }
    private static BunitContext Context()
    {
        var c = new BunitContext(); c.Services.AddScoped<DashboardBrowserClient>(); return c;
    }
    private static DashboardBrowserClient.BrowserHttpResponse Response(TranscriptPage page) =>
        new(200, JsonSerializer.SerializeToElement(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

    [Fact]
    public async Task Lazy_reader_groups_passes_encodes_all_content_and_uses_native_download()
    {
        await using var c = Context(); var id = Guid.NewGuid(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true).SetResult(Response(Page(id)));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        Assert.Empty(http.Invocations);
        view.Find("[data-transcript-load]").Click();
        Assert.Equal(2, view.FindAll("[data-transcript-session]").Count);
        Assert.Equal(5, view.FindAll("[data-transcript-message]").Count);
        Assert.Empty(view.FindAll("script, img, b, i"));
        Assert.Contains("&lt;script&gt;", view.Markup);
        Assert.Equal(3, view.FindAll("details").Count);
        Assert.Contains("Provider-exposed reasoning", view.Markup);
        Assert.Contains("No provider-exposed reasoning on this page", view.Markup);
        Assert.Contains("Application task-done guard", view.Markup);
        Assert.Contains("not proof of executed side effects", view.Markup);
        Assert.Contains("Partial", view.Markup); Assert.Contains("Truncated", view.Markup);
        var download = view.Find("a[download]");
        Assert.Equal($"/reviews/{id:D}/transcript/download", download.GetAttribute("href"));
        Assert.Single(http.Invocations["send"]);
        view.Find("select[aria-label='Transcript stage']").Change("ApplyFixes");
        Assert.Single(view.FindAll("[data-transcript-session]"));
        Assert.Contains("fix-2", view.Markup);
        Assert.Single(http.Invocations["send"]);
    }

    [Fact]
    public async Task Transcript_shows_full_session_usage_even_on_a_page_without_its_messages()
    {
        await using var c = Context(); var id = Guid.NewGuid();
        var page = Page(id);
        page = page with { Sessions = page.Sessions.Select((session, i) => i == 0
            ? session with { Usage = new(1200, 300, 1500) } : session).ToArray(), Messages = [] };
        c.JSInterop.SetupModule("./dashboard-http.js").Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true)
            .SetResult(Response(page));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click();
        var sessions = view.FindAll("[data-transcript-session]");
        Assert.Contains("Input: 1,200 tokens", sessions[0].TextContent);
        Assert.Contains("Output: 300 tokens", sessions[0].TextContent);
        Assert.Contains("Total: 1,500 tokens", sessions[0].TextContent);
        Assert.Contains("Input: unavailable", sessions[1].TextContent);
        Assert.Contains("whole session", view.Markup);
    }

    [Fact]
    public async Task Direct_verifier_exchange_is_labeled_separately_from_framework_history()
    {
        await using var c = Context(); var id = Guid.NewGuid();
        var page = Page(id);
        page = page with { Messages = page.Messages.Select(m => m with { Origin = "direct-chat-exchange" }).ToArray() };
        c.JSInterop.SetupModule("./dashboard-http.js").Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true)
            .SetResult(Response(page));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click();
        Assert.Contains("Direct chat exchange (not framework-agent history)", view.Markup);
    }

    [Theory]
    [InlineData("disabled", "Capture was disabled")]
    [InlineData("not-yet-available", "not yet available")]
    [InlineData("no-agent-session", "No agent session or verifier exchange was captured")]
    [InlineData("skipped-not-recorded", "Skipped runs")]
    [InlineData("partial", "Partial transcript")]
    [InlineData("truncated", "Truncated transcript")]
    [InlineData("expired", "expired")]
    [InlineData("legacy-unavailable", "legacy run")]
    [InlineData("legacy-not-recorded", "legacy run")]
    [InlineData("empty", "No messages were retained")]
    [InlineData("available", "Recorded session transcript")]
    [InlineData("future-state", "Unrecognized transcript state")]
    public async Task Coverage_states_are_explicit(string state, string label)
    {
        await using var c = Context(); var id = Guid.NewGuid();
        c.JSInterop.SetupModule("./dashboard-http.js").Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true)
            .SetResult(Response(new(state, id, [], [])));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click(); Assert.Contains(label, view.Markup);
        Assert.Contains("direct finding-verifier exchanges", view.Markup);
        Assert.Contains("chat-option instructions excluded", view.Markup);
        Assert.Contains("No session content is available", view.Markup);
    }

    [Theory]
    [InlineData(RunState.Running, "available after execution ends")]
    [InlineData(RunState.Queued, "available after execution ends")]
    [InlineData(RunState.Skipped, "Skipped runs")]
    public async Task Active_and_skipped_runs_never_fetch(RunState state, string label)
    {
        await using var c = Context(); var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(Guid.NewGuid(), state)));
        Assert.Contains(label, view.Markup); Assert.Empty(view.FindAll("button, a[download]")); Assert.Empty(c.JSInterop.Invocations);
    }

    [Fact]
    public async Task Paging_replaces_rows_preserves_filter_and_run_changes_clear_everything()
    {
        await using var c = Context(); var id = Guid.NewGuid(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        send.SetResult(Response(Page(id, next: 5)));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click(); view.Find("select").Change("ApplyFixes");
        send.SetResult(Response(Page(id, sequence: 6)));
        view.Find("[data-transcript-next]").Click();
        Assert.Equal(4, view.FindAll("[data-transcript-message]").Count);
        Assert.Single(view.FindAll("[data-transcript-session]"));
        Assert.Contains(http.Invocations["send"], i => Equals(i.Arguments[2], $"/reviews/{id:D}/transcript?after=5&count=50"));
        send.SetResult(Response(Page(id, next: 5))); view.Find("[data-transcript-previous]").Click();
        Assert.Contains("Page starts after sequence 0", view.Markup);
        view.Render(p => p.Add(x => x.Status, Status(id)).Add(x => x.StageFilter, "ExecuteReasoning").Add(x => x.StageFilterVersion, 1));
        Assert.Single(view.FindAll("[data-transcript-message]"));
        view.Render(p => p.Add(x => x.Status, Status(Guid.NewGuid())));
        Assert.Empty(view.FindAll("[data-transcript-message], a[download]")); Assert.Contains("Load transcript", view.Markup);
    }

    [Theory]
    [InlineData(401, "Session expired")]
    [InlineData(403, "Access denied")]
    [InlineData(404, "not found")]
    [InlineData(503, "Could not read")]
    public async Task Failed_reads_offer_recovery_and_mark_previous_content_stale(int code, string label)
    {
        await using var c = Context(); var id = Guid.NewGuid(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true); send.SetResult(Response(Page(id)));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click(); send.SetResult(new(code, null)); view.Find("[data-transcript-load]").Click();
        Assert.Contains(label, view.Markup);
        if (code is 401 or 403) Assert.Empty(view.FindAll("[data-transcript-message], a[download]"));
        else { Assert.Contains("last successful read", view.Markup); Assert.Equal(5, view.FindAll("[data-transcript-message]").Count); }
    }

    [Fact]
    public async Task Multiple_passes_in_one_stage_empty_blocks_and_unknown_content_remain_honest()
    {
        await using var c = Context(); var id = Guid.NewGuid(); var first = Guid.NewGuid(); var second = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var page = new TranscriptPage("available", id,
            [new(first, "ApplyFixes", "fix", "pass-1", now, now, false), new(second, "ApplyFixes", "fix", "pass-2", now, now, false)],
            [new(1, first, "assistant", "text", null), new(2, first, "assistant", "provider-exposed-reasoning", ""),
             new(3, first, "unknown", "unsupported", "omitted"), new(4, first, "assistant", "future-kind", "observed", Origin: "future-origin", Truncated: true)]);
        var http = c.JSInterop.SetupModule("./dashboard-http.js");
        http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true).SetResult(Response(page));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click();
        Assert.Single(view.FindAll(".transcript-stage")); Assert.Equal(2, view.FindAll("[data-transcript-session]").Count);
        Assert.Contains("pass-1", view.Markup); Assert.Contains("pass-2", view.Markup);
        Assert.Contains("No messages from this session on this page", view.Markup);
        Assert.Contains("[Empty content block]", view.Markup); Assert.Contains("No readable reasoning text", view.Markup);
        Assert.Contains("Unsupported content omitted", view.Markup); Assert.Contains("Unrecognized content kind", view.Markup);
        Assert.Contains("future-origin", view.Markup); Assert.Contains("Truncated content block", view.Markup);
        Assert.True(view.Find("[data-transcript-previous]").HasAttribute("disabled"));
        Assert.True(view.Find("[data-transcript-next]").HasAttribute("disabled"));
        view.Render(p => p.Add(x => x.Status, Status(id)).Add(x => x.StageFilter, "MissingStage").Add(x => x.StageFilterVersion, 1));
        Assert.Contains("No captured session matches this stage", view.Markup);
        Assert.Contains("not captured", view.Markup);
        view.Find("select").Change(""); Assert.Equal(2, view.FindAll("[data-transcript-session]").Count);
    }

    [Fact]
    public async Task Paging_history_is_bounded_and_cancelled_read_preserves_stale_page()
    {
        await using var c = Context(); var id = Guid.NewGuid(); var session = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        TranscriptPage PageAt(long sequence) => new("available", id, [new(session, "stage", "review", "main", now, now, false)],
            [new(sequence, session, "assistant", "text", "page")], sequence);
        send.SetResult(Response(PageAt(1)));
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        view.Find("[data-transcript-load]").Click();
        for (var sequence = 2; sequence <= 102; sequence++)
        { send.SetResult(Response(PageAt(sequence))); view.Find("[data-transcript-next]").Click(); Assert.Single(view.FindAll("[data-transcript-message]")); }
        for (var cursor = 100; cursor >= 1; cursor--)
        { send.SetResult(Response(PageAt(cursor + 1))); view.Find("[data-transcript-previous]").Click(); }
        Assert.True(view.Find("[data-transcript-previous]").HasAttribute("disabled"));
        Assert.Contains("Page starts after sequence 1", view.Markup);
        http.SetupVoid("abort", _ => true).SetVoidResult(); send.SetException(new OperationCanceledException());
        view.Find("[data-transcript-load]").Click();
        Assert.Contains("request cancelled", view.Markup); Assert.Contains("last successful read", view.Markup);
        Assert.Single(view.FindAll("[data-transcript-message]"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pending_reads_are_cancelled_on_run_change_or_dispose_and_cannot_repopulate(bool dispose)
    {
        await using var c = Context(); var id = Guid.NewGuid(); var http = c.JSInterop.SetupModule("./dashboard-http.js");
        var send = http.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        http.SetupVoid("abort", _ => true).SetVoidResult();
        var view = c.Render<SessionTranscriptView>(p => p.Add(x => x.Status, Status(id)));
        var load = view.Find("[data-transcript-load]").ClickAsync(new());
        view.WaitForAssertion(() => Assert.Single(http.Invocations["send"]));
        var request = Assert.Single(http.Invocations["send"]);
        Assert.True(request.CancellationToken?.CanBeCanceled);
        // Disposing the rendered wrapper alone does not remove the component from
        // bUnit's renderer or invoke the component's IDisposable implementation.
        if (dispose) await c.DisposeComponentsAsync();
        else view.Render(p => p.Add(x => x.Status, Status(Guid.NewGuid())));
        await load.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(request.CancellationToken?.IsCancellationRequested);
        var abort = Assert.Single(http.Invocations["abort"]);
        Assert.Equal(request.Arguments[0], Assert.Single(abort.Arguments));
        var renderCount = view.RenderCount;
        send.SetResult(Response(Page(id)));
        await c.Renderer.Dispatcher.InvokeAsync(() => { });
        Assert.Equal(renderCount, view.RenderCount);
        if (dispose) Assert.True(view.IsDisposed);
        else
        {
            Assert.Empty(view.FindAll("[data-transcript-message], a[download]"));
            Assert.False(view.Find("[data-transcript-load]").HasAttribute("disabled"));
        }
    }
}

using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class CommandPanelRunNavigationTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static RunWorklistItem Item(string title, bool attention = false) => new(new("org", "Project", "repo", 42),
        new(Guid.NewGuid(), "head", RunKind.ReviewDraft, RunState.Completed, StartedAt: Now),
        Title: title, RepositoryName: "Repository", CurrentHeadSha: "head", PendingDecisions: attention ? 1 : 0);
    private static RunWorklistResponse Data(params RunWorklistItem[] items) => new(items, false, 0, 20, Now, Now, false, true, []);
    private static BunitContext Context()
    {
        var c = new BunitContext();
        c.Services.AddScoped<DashboardBrowserClient>();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        return c;
    }
    private static void History(BunitContext c, RunWorklistItem[] attention, RunWorklistItem[] recent)
    {
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=true"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(attention))));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=false"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(recent))));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Global_panel_searches_attention_and_recent_runs_and_opens_only_the_selected_run(bool selectAttention)
    {
        await using var c = Context();
        var attention = Item("Review payment validation", true);
        var recent = Item("Inventory refresh") with { Pr = new("org", "Warehouse", "other-repo", 99) };
        History(c, [attention], [attention, recent]);
        var panel = c.Render<NavigationCommands>();
        Assert.DoesNotContain(c.JSInterop.Invocations, i => i.Identifier == "send");

        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Equal(2, panel.FindAll("[data-palette-run]").Count));
        Assert.Contains("Review payment validation", panel.Find("[data-run-group='attention']").TextContent);
        Assert.Contains("Inventory refresh", panel.Find("[data-run-group='recent']").TextContent);
        var requests = c.JSInterop.Invocations.Where(i => i.Identifier == "send").ToArray();
        Assert.Equal(2, requests.Length);
        Assert.All(requests, i => { Assert.Equal("GET", i.Arguments[1]); Assert.Contains("count=20", (string)i.Arguments[2]!); });
        panel.Find("[data-palette-search]").Input(selectAttention ? "payment" : "Warehouse");
        var result = Assert.Single(panel.FindAll("[data-palette-run]"));
        var chosen = selectAttention ? attention : recent;
        Assert.Equal(chosen.Run.RunId.ToString("D"), result.GetAttribute("data-palette-run"));
        result.Click();

        Assert.EndsWith($"/dashboard/runs/{chosen.Run.RunId}", c.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Empty(panel.FindAll("dialog"));
        Assert.Equal(2, c.JSInterop.Invocations.Count(i => i.Identifier == "send"));
    }

    [Theory]
    [InlineData(RunKind.ReviewDraft, RunState.Completed, "")]
    [InlineData(RunKind.ReviewDraft, RunState.Running, "?section=execution")]
    [InlineData(RunKind.Review, RunState.Completed, "?section=execution")]
    [InlineData(RunKind.Resolve, RunState.Failed, "?section=execution")]
    public async Task Selected_run_uses_the_same_destination_as_the_worklist(RunKind kind, RunState state, string suffix)
    {
        await using var c = Context();
        var item = Item("Selected run");
        item = item with { Run = item.Run with { Kind = kind, State = state }, BrowserUrl = "javascript:alert(1)" };
        History(c, [], [item]);
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        panel.Find("[data-palette-run]").Click();
        Assert.EndsWith($"/dashboard/runs/{item.Run.RunId}{suffix}", c.Services.GetRequiredService<NavigationManager>().Uri);
    }

    [Fact]
    public async Task Search_covers_full_run_identity_and_metadata_fallback_without_fetching_per_keystroke()
    {
        await using var c = Context();
        var item = Item("Metadata unavailable") with { Title = null, RepositoryName = null };
        History(c, [], [item]);
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        Assert.Contains("PR #42", panel.Markup);
        foreach (var query in new[] { "42", "repo", "Project", "org", item.Run.RunId.ToString("D"), "head" })
        {
            panel.Find("[data-palette-search]").Input(query);
            Assert.Single(panel.FindAll("[data-palette-run]"));
        }
        panel.Find("[data-palette-search]").Input("not a matching command or run");
        Assert.Empty(panel.FindAll("[data-palette-run]"));
        Assert.Contains("No matching runs", panel.Markup);
        Assert.Equal(2, c.JSInterop.Invocations.Count(i => i.Identifier == "send"));
        Assert.Empty(panel.FindAll("script"));
    }

    [Theory]
    [InlineData(503, "Could not load")]
    [InlineData(429, "Too many requests")]
    [InlineData(401, "Session expired")]
    [InlineData(403, "Access denied")]
    public async Task Run_loading_failures_remain_explicit_and_never_block_static_commands(int status, string message)
    {
        await using var c = Context();
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true).SetResult(new(status, null));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Contains(message, panel.Markup));
        Assert.Empty(panel.FindAll("[data-palette-run]"));
        panel.Find("[data-palette-command='new-review']").Click();
        Assert.EndsWith("/dashboard/start", c.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.All(c.JSInterop.Invocations.Where(i => i.Identifier == "send"), i => Assert.Equal("GET", i.Arguments[1]));
    }

    [Fact]
    public async Task A_failed_attention_query_does_not_hide_recent_runs_or_claim_no_attention_exists()
    {
        await using var c = Context();
        var recent = Item("Recent run");
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=true"))
            .SetResult(new(503, null));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=false"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(recent))));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Contains("Could not load", panel.Markup));
        Assert.Single(panel.FindAll("[data-palette-run]"));
        Assert.Contains("Recent run", panel.Find("[data-run-group='recent']").TextContent);
        Assert.DoesNotContain("No runs need attention", panel.Markup);
    }

    [Fact]
    public async Task Snapshot_warnings_and_unknown_head_status_stay_visible_and_titles_remain_encoded()
    {
        await using var c = Context();
        var item = Item("<script>untrusted title</script>", true) with { CurrentHeadSha = null };
        var data = Data(item) with { InventoryStale = true, InventoryComplete = false, SourceWarnings = ["Metadata unavailable"] };
        c.JSInterop.SetupModule("./dashboard-http.js").Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true)
            .SetResult(new(200, JsonSerializer.SerializeToElement(data)));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        Assert.Contains("stale or incomplete", panel.Markup);
        Assert.Contains("Head status unknown", panel.Find("[data-palette-run]").TextContent);
        Assert.Contains("<script>untrusted title</script>", panel.Find("[data-palette-run]").TextContent);
        Assert.Empty(panel.FindAll("script"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Newest_snapshot_determines_attention_for_the_same_run_without_duplicates(bool newerAttention)
    {
        await using var c = Context();
        var pending = Item("Decision pending", true);
        var complete = pending with { Title = "Decisions complete", PendingDecisions = 0 };
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=true"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(pending) with { GeneratedAt = Now.AddSeconds(newerAttention ? 1 : 0) })));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=false"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(complete) with { GeneratedAt = Now.AddSeconds(newerAttention ? 0 : 1) })));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        var group = newerAttention ? "attention" : "recent";
        Assert.Contains(newerAttention ? "Decision pending" : "Decisions complete", panel.Find($"[data-run-group='{group}']").TextContent);
    }

    [Theory]
    [InlineData(PullRequestState.Completed, "PR completed")]
    [InlineData(PullRequestState.Abandoned, "PR abandoned")]
    public async Task Closed_pr_runs_are_labeled_recent_history_not_attention_in_the_command_panel(PullRequestState state, string label)
    {
        await using var c = Context();
        var item = Item("Historical PR", true) with { PullRequestState = state };
        History(c, [], [item]);
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        Assert.Empty(panel.FindAll("[data-run-group='attention'] [data-palette-run]"));
        Assert.Contains(label, panel.Find("[data-run-group='recent']").TextContent);
        panel.Find("[data-palette-search]").Input(label);
        Assert.Single(panel.FindAll("[data-palette-run]"));
    }

    [Fact]
    public async Task Newer_closed_pr_metadata_also_updates_other_runs_from_the_older_attention_snapshot()
    {
        await using var c = Context();
        var old = Item("Old title", true) with { PullRequestState = PullRequestState.Active };
        var other = old with { Pr = old.Pr with { RepositoryId = "other" }, Run = old.Run with { RunId = Guid.NewGuid() } };
        var latest = old with { Run = old.Run with { RunId = Guid.NewGuid() }, Title = "Historical title", PullRequestState = PullRequestState.Completed };
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=true"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(old, other))));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=false"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(latest) with { GeneratedAt = Now.AddSeconds(1) })));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Equal(3, panel.FindAll("[data-palette-run]").Count));
        Assert.Equal(other.Run.RunId.ToString("D"), Assert.Single(panel.FindAll("[data-run-group='attention'] [data-palette-run]")).GetAttribute("data-palette-run"));
        Assert.Equal(2, panel.FindAll("[data-run-group='recent'] [data-palette-run]").Count);
        Assert.All(panel.FindAll("[data-run-group='recent'] [data-palette-run]"), row => Assert.Contains("PR completed", row.TextContent));
    }

    [Fact]
    public async Task Any_authentication_failure_discards_the_other_run_snapshot()
    {
        await using var c = Context();
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=true"))
            .SetResult(new(401, null));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => ((string)i.Arguments[2]!).Contains("attentionOnly=false"))
            .SetResult(new(200, JsonSerializer.SerializeToElement(Data(Item("Older response")))));
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Contains("Session expired", panel.Markup));
        Assert.Empty(panel.FindAll("[data-palette-run]"));
        Assert.DoesNotContain("Older response", panel.Markup);
    }

    [Fact]
    public async Task Closing_the_panel_cancels_pending_reads_and_reopening_fetches_a_fresh_snapshot()
    {
        await using var c = Context();
        var module = c.JSInterop.SetupModule("./dashboard-http.js");
        var pending = module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true);
        module.SetupVoid("abort", _ => true).SetVoidResult();
        var panel = c.Render<NavigationCommands>();
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        Assert.Contains("Loading runs", panel.Markup);
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("escape"));
        panel.WaitForAssertion(() => Assert.Equal(2, module.Invocations.Count(i => i.Identifier == "abort")));
        Assert.Empty(panel.FindAll("dialog"));
        pending.SetResult(new(200, JsonSerializer.SerializeToElement(Data(Item("Fresh run")))));
        await panel.InvokeAsync(() => panel.Instance.ExecuteCommand("commands"));
        panel.WaitForAssertion(() => Assert.Single(panel.FindAll("[data-palette-run]")));
        Assert.Contains("Fresh run", panel.Markup);
    }
}

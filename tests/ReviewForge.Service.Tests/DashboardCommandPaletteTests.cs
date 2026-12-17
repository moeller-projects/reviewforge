using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DashboardCommandPaletteTests
{
    private static BunitContext Context()
    {
        var c = new BunitContext();
        c.Services.AddScoped<DashboardBrowserClient>();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        c.JSInterop.SetupModule("./dashboard-http.js").Setup<DashboardBrowserClient.BrowserHttpResponse>("send", _ => true)
            .SetResult(new(503, null));
        return c;
    }
    [Fact]
    public void Search_enter_runs_first_available_command_and_disabled_reasons_are_discoverable()
    {
        using var c = new BunitContext();
        var calls = new List<string>();
        var view = c.Render<CommandPalette>(p => p.Add(x => x.Commands, new[] { new DashboardCommand("blocked", "Review blocked", "a"), new("allowed", "Review allowed", "d") })
            .Add(x => x.BlockReason, id => id == "blocked" ? "Refresh required" : null).Add(x => x.OnCommand, id => calls.Add(id)));
        Assert.True(view.Find("[data-palette-command='blocked']").HasAttribute("disabled"));
        Assert.Contains("Refresh required", view.Markup);
        view.Find("input").Input("Review");
        view.Find("[data-palette-command='allowed']").Click();
        Assert.Equal("allowed", Assert.Single(calls));
        view.Find("input").Input("unmatched");
        Assert.Single(calls);
        Assert.Contains("No matching commands", view.Markup);
        Assert.Contains("new-normal", DashboardCommand.Keys([new("new-normal", "Normal", "n")]));
    }

    [Theory]
    [InlineData("new-review", "/dashboard/start")]
    [InlineData("new-draft", "/dashboard/start?mode=draft")]
    [InlineData("new-normal", "/dashboard/start?mode=normal")]
    public async Task Global_commands_open_review_flows_without_submission(string command, string expected)
    {
        await using var c = Context();
        var view = c.Render<NavigationCommands>();
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        view.Find("[data-palette-command='" + command + "']").Click();
        Assert.EndsWith(expected, c.Services.GetRequiredService<NavigationManager>().Uri);
        Assert.Empty(view.FindAll("dialog"));
        Assert.All(c.JSInterop.Invocations.Where(i => i.Identifier == "send"), i => Assert.Equal("GET", i.Arguments[1]));
    }

    [Fact]
    public async Task Global_preferences_search_escape_and_disposal_are_scoped_and_do_not_replay()
    {
        await using var c = Context();
        var module = c.JSInterop.SetupModule("./dashboard-commands.js");
        module.Setup<FindingWorkspace.CommandPreferences?>("attach", _ => true).SetResult(new(true, false));
        module.Setup<FindingWorkspace.CommandPreferences?>("scopePreferences", _ => true).SetResult(new(true, false));
        var view = c.Render<NavigationCommands>();
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.True(view.Find("input[type=checkbox]").HasAttribute("checked"));
        view.Find("input[type=checkbox]").Change(false);
        Assert.Contains(module.Invocations, i => i.Identifier == "savePreferences" && Equals(i.Arguments[2], false));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("escape"));
        Assert.Empty(view.FindAll("dialog"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("search"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("unknown"));
        Assert.Contains(module.Invocations, i => i.Identifier == "focusSearch");
        await view.InvokeAsync(() => view.Instance.DisposeAsync().AsTask());
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.Empty(view.FindAll("dialog"));
        Assert.Contains(module.Invocations, i => i.Identifier == "detach");
    }
}

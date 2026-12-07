using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingCommandTests
{
    private static RunFindingDto Row(string id) => new(id, new("RULE", id, "high", "bug", "claim", null, null, new("file", 1, 2), false), null, null, false, null, 0, false, null, false, true);

    [Fact]
    public async Task Single_decision_commands_reveal_reason_and_never_implicitly_publish()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a" };
        var saves = new List<SetFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.Findings, new[] { Row("a"), Row("b") })
            .Add(x => x.HeadSha, "head").Add(x => x.OnSave, r => saves.Add(r)));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("approve"));
        Assert.Equal(FindingDecisionState.Approved, Assert.Single(saves).State);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("reject"));
        Assert.Single(view.FindAll("dialog"));
        Assert.True(view.Find("[data-save-decision]").HasAttribute("disabled"));
        view.Find("textarea").Input("required reason");
        Assert.True(view.Find("[data-command='approve']").HasAttribute("disabled"));
        view.Find("[data-save-decision]").Click();
        Assert.Equal("required reason", saves.Last().Reason);
        Assert.Equal(0, saves.Last().ExpectedVersion);
    }

    [Fact]
    public async Task Navigation_bounds_and_search_preserve_identity_without_selection()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a" };
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.Findings, new[] { Row("a"), Row("b") }).Add(x => x.HeadSha, "head"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("previous")); Assert.Equal("a", state.FocusedId);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("last")); Assert.Equal("b", state.FocusedId);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("next")); Assert.Equal("b", state.FocusedId);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("first")); Assert.Equal("a", state.FocusedId);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("inspect"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("search"));
        Assert.Empty(view.FindAll("dialog"));
        view.Find("input[type=search]").Input("no matching findings");
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("next"));
        Assert.Contains("No matching findings", view.Markup);
        view.Render(p => p.Add(x => x.Disabled, true));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("approve"));
        Assert.Contains("unavailable", view.Markup);
    }

    [Fact]
    public async Task Searchable_palette_preferences_and_guarded_commands_share_handlers()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a" };
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.Findings, new[] { Row("a"), Row("b") }).Add(x => x.HeadSha, "head"));
        view.Find(".command-help").Click();
        Assert.Single(view.FindAll("dialog"));
        view.Find("[aria-label='Single-letter shortcuts']").Change(true);
        view.Find("[aria-label='Advance after saving']").Change(false);
        Assert.False(state.Advance);
        view.Find("[aria-label='Find a command']").Input("next finding");
        view.Find("[data-palette-command='next']").Click();
        Assert.Equal("b", state.FocusedId);
        Assert.Empty(view.FindAll("dialog"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("defer"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("reset"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("unknown"));
        await view.InvokeAsync(() => view.Instance.DisposeAsync().AsTask());
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.Empty(view.FindAll("dialog"));
    }
}

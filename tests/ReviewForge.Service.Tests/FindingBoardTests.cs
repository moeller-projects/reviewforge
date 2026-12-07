using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingBoardTests
{
    private static RunFindingDto Row(string id, FindingDecisionState? state = null) => new(id,
        new("RULE", id, "high", "bug", "claim", null, null, new("file.cs", 1, 2), false), null, null, false,
        state is null ? null : new(Guid.NewGuid(), id, "head", state.Value, null, "dashboard-session", DateTimeOffset.UtcNow, 3), 3, false, null, false, true);

    [Theory]
    [InlineData("Approved", FindingDecisionState.Approved)]
    [InlineData("Deferred", FindingDecisionState.Deferred)]
    [InlineData("Pending", FindingDecisionState.Pending)]
    public async Task Menu_moves_one_versioned_card_and_waits_for_authoritative_placement(string target, FindingDecisionState expected)
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a", Advance = true };
        var saves = new List<SetFindingDecisionRequest>();
        var gate = new TaskCompletionSource();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a", FindingDecisionState.Rejected), Row("b") })
            .Add(x => x.OnSave, async r => { saves.Add(r); await gate.Task; }));
        var menu = view.Find("[data-board-card='a'] details.card-decisions");
        Assert.False(menu.HasAttribute("open"));
        Assert.Equal("Decision actions for a", menu.QuerySelector("summary")!.GetAttribute("aria-label"));
        Assert.Empty(view.FindAll(".card-move"));
        var move = view.Find($"[aria-label='Move a to {target}']").ClickAsync(new());
        view.WaitForAssertion(() => Assert.Single(saves));
        Assert.Single(view.FindAll("[data-board-column='Rejected'] [data-board-card='a']"));
        await view.InvokeAsync(() => view.Instance.MoveCard("a", target));
        Assert.Single(saves);
        gate.SetResult(); await move;
        Assert.Equal(new SetFindingDecisionRequest("a", "head", expected, null, 3), Assert.Single(saves));
        Assert.True(state.Advance);
    }

    [Fact]
    public async Task Drag_rejection_pins_one_reason_and_invalid_blocked_or_modal_moves_do_not_save()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a" }; var saves = new List<SetFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b") }).Add(x => x.OnSave, r => saves.Add(r)));
        foreach (var target in new[] { "Bogus", "999", "Pending" }) await view.InvokeAsync(() => view.Instance.MoveCard("a", target));
        await view.InvokeAsync(() => view.Instance.MoveCard("missing", "Approved"));
        Assert.Empty(saves);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("inspect"));
        await view.InvokeAsync(() => view.Instance.MoveCard("a", "Approved"));
        Assert.Empty(saves);
        view.Find("[data-dialog-cancel]").Click();
        view.Find("[aria-label='Move b to Rejected']").Click();
        Assert.Equal("b", Assert.Single(state.Rejection!.Entries).FindingId);
        Assert.Single(view.FindAll("dialog"));
        Assert.Empty(saves);
    }

    [Fact]
    public void Phone_column_tracks_focused_decision_but_respects_intentionally_empty_column()
    {
        using var c = new BunitContext();
        var state = new FindingWorkspaceState { FocusedId = "a" }; var row = Row("a");
        var view = c.Render<FindingBoard>(p => p.Add(x => x.State, state).Add(x => x.Findings, new[] { row })
            .Add(x => x.BlockReason, _ => null).Add(x => x.OnMove, (_, _) => Task.CompletedTask));
        view.Find("[aria-label='Board column']").Change("Deferred");
        view.Render();
        Assert.Single(view.FindAll("[data-board-column='Deferred'].phone-active"));
        var changed = row with { Decision = new(Guid.NewGuid(), "a", "head", FindingDecisionState.Approved, null, "dashboard-session", DateTimeOffset.UtcNow, 4), DecisionVersion = 4 };
        view.Render(p => p.Add(x => x.Findings, new[] { changed }));
        Assert.Single(view.FindAll("[data-board-column='Approved'].phone-active"));
        view.Find("[aria-label='Board column']").Change("missing");
        Assert.Single(view.FindAll("[data-board-column='Approved'].phone-active"));
        view.Render(p => p.Add(x => x.ReadOnly, true));
        Assert.Empty(view.FindAll(".card-decisions"));
    }

    [Fact]
    public async Task Blocked_moves_and_hidden_or_disposed_commands_never_save()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a" }; var saves = new List<SetFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a") }).Add(x => x.OnSave, r => saves.Add(r)).Add(x => x.Disabled, true));
        Assert.All(view.FindAll(".card-decisions button"), button => Assert.True(button.HasAttribute("disabled")));
        await view.InvokeAsync(() => view.Instance.MoveCard("a", "Approved"));
        view.Render(p => p.Add(x => x.Disabled, false).Add(x => x.Hidden, true));
        await view.InvokeAsync(() => view.Instance.MoveCard("a", "Approved"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("approve"));
        await view.InvokeAsync(() => view.Instance.DisposeAsync().AsTask());
        Assert.Empty(saves);
    }
}

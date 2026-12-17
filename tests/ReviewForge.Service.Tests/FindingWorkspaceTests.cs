using Bunit;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingWorkspaceTests
{
    private static RunFindingDto Row(string id, FindingDecisionState state = FindingDecisionState.Pending, bool editable = true) => new(id,
        new("RULE", id, "high", "bug", "Evidence", "code", null, new("file.cs", 1, 2), false),
        new("RULE", id, "high", "bug", "Accepted", null, null, new("file.cs", 1, 2), false), null, false,
        new(Guid.NewGuid(), id, "head", state, null, "dashboard-session", DateTimeOffset.UtcNow, 3), 3, false, null, true, editable);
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
    public async Task Filtering_reconciles_keyboard_target_and_never_approves_a_hidden_card()
    {
        await using var c = Context();
        var state = new FindingWorkspaceState { FocusedId = "a" };
        var saves = new List<SetFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b") }).Add(x => x.OnSave, r => saves.Add(r)));
        view.Find("input[type=search]").Input("b");
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("approve"));
        Assert.Equal("b", Assert.Single(saves).FindingId);
        Assert.Equal("b", state.FocusedId);
    }

    [Theory]
    [InlineData("Unpublished", "b")]
    [InlineData("Unknown", "a")]
    public async Task Local_unknown_publication_overlay_defines_both_visible_and_bulk_scope(string publication, string target)
    {
        await using var c = Context();
        var state = new FindingWorkspaceState { Publication = publication };
        var batches = new List<BatchFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Unknown, new HashSet<string> { "a" }).Add(x => x.Findings, new[] { Row("a"), Row("b") }).Add(x => x.OnBatch, r => batches.Add(r)));
        Assert.Equal(target, view.Find("[data-finding-id]").GetAttribute("data-finding-id"));
        view.Find("[data-command='batch-approve']").Click();
        view.Find("[data-confirm-approval]").Click();
        Assert.Equal(target, Assert.Single(Assert.Single(batches).Selections).FindingId);
    }

    [Fact]
    public async Task Details_palette_close_restores_heading_focus_before_further_navigation()
    {
        await using var c = Context();
        var focus = c.JSInterop.SetupModule("./dashboard-findings.js");
        focus.SetupVoid("focus", _ => true).SetVoidResult();
        var state = new FindingWorkspaceState { FocusedId = "a" };
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head").Add(x => x.Findings, new[] { Row("a"), Row("b") }));
        view.Find("[data-finding-id='a']").Click();
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.Equal("palette", focus.Invocations.Last(i => i.Identifier == "focus").Arguments[1]);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("escape"));
        Assert.Single(view.FindAll("dialog .finding-evidence[aria-label='Candidate']"));
        Assert.Equal("inspector", focus.Invocations.Last(i => i.Identifier == "focus").Arguments[1]);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("next"));
        Assert.Equal("b", state.FocusedId);
        Assert.Single(view.FindAll("dialog"));
        Assert.Equal("inspector", focus.Invocations.Last(i => i.Identifier == "focus").Arguments[1]);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.Equal("inspector", focus.Invocations.Last(i => i.Identifier == "focus").Arguments[1]);
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("escape"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("commands"));
        Assert.Empty(view.FindAll("dialog"));
        Assert.Equal("card", focus.Invocations.Last(i => i.Identifier == "focus").Arguments[1]);
    }

    [Fact]
    public void Board_is_the_only_view_and_details_are_lazy_modal_content()
    {
        using var c = Context();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, new FindingWorkspaceState()).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b", FindingDecisionState.Approved) }));
        Assert.Single(view.FindAll(".finding-board"));
        Assert.Empty(view.FindAll(".finding-queue, .finding-inspector, [data-view], [data-pane-size], .board-card input"));
        Assert.Empty(view.FindAll(".finding-evidence"));
        view.Find("[data-finding-id='a']").Click();
        Assert.Single(view.FindAll("dialog .finding-evidence[aria-label='Candidate']"));
        Assert.Contains("a", view.Find("dialog").TextContent);
    }

    [Fact]
    public async Task Bulk_approval_freezes_filtered_pending_versions_and_waits_for_confirmation()
    {
        await using var c = Context();
        var state = new FindingWorkspaceState { Search = "a" };
        var requests = new List<BatchFindingDecisionRequest>();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b"), Row("approved", FindingDecisionState.Approved) })
            .Add(x => x.OnBatch, r => requests.Add(r)));
        view.Find("[data-command='batch-approve']").Click();
        Assert.Empty(requests);
        Assert.Contains("matching", view.Find("dialog").TextContent);
        state.Search = "b";
        view.Find("[data-confirm-approval]").Click();
        var request = Assert.Single(requests);
        Assert.Equal("a", Assert.Single(request.Selections).FindingId);
        Assert.Equal(3, request.Selections[0].ExpectedVersion);
    }

    [Fact]
    public async Task Modal_navigation_keeps_details_open_and_dirty_drafts_require_explicit_discard()
    {
        await using var c = Context();
        var state = new FindingWorkspaceState { FocusedId = "a", Advance = false };
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b") }));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("inspect"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("next"));
        Assert.Equal("b", state.FocusedId);
        Assert.Single(view.FindAll("dialog"));
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("reject"));
        Assert.True(state.Drafts["b"].Dirty);
        view.Find("textarea").Input("retain reason");
        await view.InvokeAsync(() => view.Instance.ExecuteCommand("previous"));
        Assert.Equal("b", state.FocusedId);
        view.Find("[data-dialog-cancel]").Click();
        Assert.Single(view.FindAll("[data-keep-draft]"));
        Assert.Equal("retain reason", state.Drafts["b"].Reason);
        view.Find("[data-discard-draft]").Click();
        Assert.Empty(view.FindAll("dialog"));
        Assert.False(state.Drafts.ContainsKey("b"));
    }

    [Fact]
    public async Task Bulk_rejection_opens_shared_reason_without_moving_or_saving()
    {
        await using var c = Context();
        var state = new FindingWorkspaceState();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Row("a"), Row("b") }));
        view.Find("[data-command='batch-reject']").Click();
        Assert.Equal(2, state.Rejection!.Entries.Count);
        Assert.Single(view.FindAll("[aria-label='Shared rejection reason']"));
        Assert.True(view.Find("[data-rejection-save]").HasAttribute("disabled"));
    }

    [Fact]
    public void Ordinary_findings_are_read_only_pipeline_groups_not_human_pending()
    {
        using var c = Context();
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, new FindingWorkspaceState()).Add(x => x.HeadSha, "head")
            .Add(x => x.ReadOnly, true).Add(x => x.Findings, new[] { Row("a", editable: false) }));
        Assert.Single(view.FindAll("[data-board-column='Accepted']"));
        Assert.Empty(view.FindAll("[data-board-column='Pending'], [data-command='batch-approve'], [draggable='true']"));
    }
}

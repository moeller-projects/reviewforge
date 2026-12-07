using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class PrPickerTests
{
    [Fact]
    public async Task Picker_searches_and_deliberately_selects_without_draft_capability_or_rerun_gates()
    {
        await using var context = new BunitContext();
        PrKey? selected = null;
        var draft = Row(1, "One", draft: true) with { CanRerun = false };
        var component = context.Render<PrPicker>(p => p.Add(x => x.Rows, [draft, Row(2, "Two")])
            .Add(x => x.OnSelected, key => selected = key));
        component.Find("input[data-queue-search]").Input("One");
        var button = Assert.Single(component.FindAll("button.draft-pr-choice"));
        Assert.Contains("Draft PR", button.TextContent);
        Assert.False(button.HasAttribute("disabled"));
        button.Click();
        Assert.Equal(draft.PullRequest.Candidate.Key, selected);
        component.Render(p => p.Add(x => x.SelectedKey, selected));
        Assert.Equal("true", component.Find("button.draft-pr-choice").GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task Active_claim_and_page_lock_disable_selection_with_explanations()
    {
        await using var context = new BunitContext();
        var selected = 0;
        var row = Row(1, "One");
        var component = context.Render<PrPicker>(p => p.Add(x => x.Rows,
            [row with { ActiveBlocker = new(Guid.NewGuid(), "head", RunKind.ReviewDraft, RunState.Running) }])
            .Add(x => x.OnSelected, _ => selected++));
        Assert.True(component.Find("button.draft-pr-choice").HasAttribute("disabled"));
        Assert.Contains("A run is already in flight", component.Markup);
        component.Find("button.draft-pr-choice").Click();
        Assert.Equal(0, selected);
        component.Render(p => p.Add(x => x.Disabled, true).Add(x => x.Rows, [row]));
        Assert.True(component.Find("input").HasAttribute("disabled"));
        Assert.True(component.Find("button.draft-pr-choice").HasAttribute("disabled"));
        component.Find("button.draft-pr-choice").Click();
        Assert.Equal(0, selected);
    }

    [Fact]
    public async Task Empty_search_has_clear_feedback()
    {
        await using var context = new BunitContext();
        var component = context.Render<PrPicker>(p => p.Add(x => x.Rows, [Row(1, "One")]));
        component.Find("input").Input("absent");
        Assert.Empty(component.FindAll("button.draft-pr-choice"));
        Assert.Contains("No matching pull requests", component.Markup);
    }

    private static DashboardRow Row(int id, string repository, bool draft = false)
    {
        var source = new FakePullRequestSource();
        return new(new(new(new("org", "Project", repository, id), source.Pr with { Id = id, IsDraft = draft },
            "main", "author", "Ada"), repository, "https://example.com/pr"), false, true);
    }
}

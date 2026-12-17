using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class RunWorklistComponentTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly PrKey Key = new("org", "project", "repo", 42);

    [Fact]
    public async Task Attention_opens_relevant_revision_and_leaves_old_history_collapsed()
    {
        await using var context = new BunitContext();
        var recent = Item("new", Now, pending: 1);
        var old = Item("old", Now.AddHours(-1));
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [old, recent]).Add(x => x.Now, Now));

        Assert.Equal("true", component.Find(".worklist-pr-toggle").GetAttribute("aria-expanded"));
        Assert.Equal(2, component.FindAll(".worklist-revision-toggle").Count);
        var visibleRun = Assert.Single(component.FindAll(".worklist-run-link"));
        Assert.Equal($"/dashboard/runs/{recent.Run.RunId}", visibleRun.GetAttribute("href"));
        Assert.Contains("Current head", component.Markup);
        Assert.Contains("1 pending", component.Markup);
        Assert.DoesNotContain("<progress", component.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Summary_uses_view_appropriate_run_but_time_always_explains_group_order(bool attentionOnly)
    {
        await using var context = new BunitContext();
        var recent = Item("new", Now.AddMinutes(-10));
        var failure = Item("new", Now.AddHours(-2));
        failure = failure with { Run = failure.Run with { State = RunState.Failed } };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [failure, recent])
            .Add(x => x.AttentionOnly, attentionOnly).Add(x => x.Now, Now));

        var summary = component.Find(".worklist-pr-summary");
        var selected = attentionOnly ? failure : recent;
        var expectedUrl = $"/dashboard/runs/{selected.Run.RunId}" + (attentionOnly ? "?section=execution" : "");
        Assert.Equal(expectedUrl, summary.QuerySelector(".worklist-primary")!.GetAttribute("href"));
        Assert.Equal(attentionOnly ? "Inspect failure" : "Continue review", summary.QuerySelector(".worklist-next")!.TextContent);
        Assert.Equal(attentionOnly ? "Failed" : "Completed", summary.QuerySelector(".badge")!.TextContent);
        Assert.Contains("10m ago", summary.TextContent);
        Assert.Equal(DashboardPresentation.Time(recent.ObservedAt), summary.QuerySelector("span[aria-label]")!.GetAttribute("aria-label"));
    }

    [Fact]
    public async Task Superseded_draft_has_no_attention_badge_and_remains_collapsed_in_all_recent()
    {
        await using var context = new BunitContext();
        var old = Item("old", Now.AddHours(-1), pending: 1);
        var recent = Item("new", Now);
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [old, recent]).Add(x => x.AttentionOnly, false));

        Assert.Equal("false", component.Find(".worklist-pr-toggle").GetAttribute("aria-expanded"));
        component.Find(".worklist-pr-toggle").Click();
        Assert.DoesNotContain("Needs attention", component.Find(".worklist-history").TextContent);
        Assert.All(component.FindAll(".worklist-revision-toggle"), button => Assert.Equal("false", button.GetAttribute("aria-expanded")));
        component.FindAll(".worklist-revision-toggle")[1].Click();
        Assert.Contains("1 pending decisions", component.Markup);
        Assert.Contains(component.FindAll("a"), a => a.GetAttribute("href") == $"/dashboard/runs/{old.Run.RunId}");
    }

    [Theory]
    [InlineData(null, "new")]
    [InlineData("head", null)]
    [InlineData("head", " ")]
    public async Task Uncertain_head_attention_is_explicit_in_summary_and_revision(string? head, string? currentHead)
    {
        await using var context = new BunitContext();
        var item = Item(head, Now, pending: 1) with { CurrentHeadSha = currentHead };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]));

        Assert.Contains("Head status unknown", component.Find(".worklist-pr-summary").TextContent);
        component.Find(".worklist-pr-toggle").Click();
        var revision = component.Find(".worklist-revision-toggle");
        Assert.Contains("Head status unknown", revision.TextContent);
        Assert.Contains("Needs attention", revision.TextContent);
        Assert.DoesNotContain("Current head", revision.TextContent);
    }

    [Theory]
    [InlineData(PullRequestState.Completed, "PR completed")]
    [InlineData(PullRequestState.Abandoned, "PR abandoned")]
    [InlineData(PullRequestState.Unknown, "PR status unknown")]
    public async Task History_labels_pr_lifecycle_separately_from_run_completion(PullRequestState state, string label)
    {
        await using var context = new BunitContext();
        var item = Item("new", Now, pending: 1) with { PullRequestState = state };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]).Add(x => x.AttentionOnly, false));
        Assert.Contains(label, component.Find(".worklist-pr-summary").TextContent);
        Assert.Contains("Completed", component.Find(".worklist-pr-summary .badge").TextContent);
        Assert.Equal(state == PullRequestState.Unknown ? "Review 1 findings" : "Open historical run", component.Find(".worklist-next").TextContent);
        component.Render(p => p.Add(x => x.AttentionOnly, true));
        Assert.Equal(state == PullRequestState.Unknown ? 1 : 0, component.FindAll(".worklist-pr-summary").Count);
    }

    [Fact]
    public async Task User_collapse_survives_refresh()
    {
        await using var context = new BunitContext();
        var item = Item("new", Now, pending: 1);
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]));
        component.Find(".worklist-pr-toggle").Click();
        component.Find(".worklist-pr-toggle").Click();

        component.Render(p => p.Add(x => x.Items, [item with { PendingDecisions = 2 }]));

        Assert.Equal("false", component.Find(".worklist-pr-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(component.FindAll(".worklist-run-link"));
        component.Find(".worklist-pr-toggle").Click();
        Assert.Contains("2 pending", component.Markup);
    }

    [Fact]
    public async Task All_view_can_expand_closed_pr_history_and_unknown_revision_without_metadata()
    {
        await using var context = new BunitContext();
        var item = Item(null, Now) with { Title = null, RepositoryName = null };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]).Add(x => x.AttentionOnly, false));

        Assert.Contains("PR #42", component.Markup);
        component.Find(".worklist-pr-toggle").Click();
        Assert.Contains("org / project / repo", component.Markup);
        Assert.Contains("Unknown revision", component.Markup);
        component.Find(".worklist-revision-toggle").Click();
        Assert.Single(component.FindAll(".worklist-run-link"));
        Assert.Contains("Findings unavailable", component.Markup);
        Assert.DoesNotContain("Current head", component.Markup);
    }

    [Fact]
    public async Task Newly_attention_worthy_run_expands_unless_user_made_a_manual_choice()
    {
        await using var context = new BunitContext();
        var item = Item("new", Now);
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]).Add(x => x.AttentionOnly, false));
        Assert.Equal("false", component.Find(".worklist-pr-toggle").GetAttribute("aria-expanded"));
        component.Render(p => p.Add(x => x.Items, [item with { PendingDecisions = 1 }]));
        Assert.Contains("Review 1 findings", component.Markup);
        Assert.Empty(component.FindAll(".worklist-run-link"));
        component.Find(".worklist-pr-toggle").Click();
        Assert.Single(component.FindAll(".worklist-run-link"));
        component.Find(".worklist-pr-toggle").Click();
        component.Render(p => p.Add(x => x.Items, [item with { PendingDecisions = 2 }]));
        Assert.Empty(component.FindAll(".worklist-run-link"));
    }

    [Fact]
    public async Task Manual_expansion_survives_search_removal_and_attention_filters()
    {
        await using var context = new BunitContext();
        var item = Item("new", Now, pending: 1);
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]));
        component.Find(".worklist-pr-toggle").Click();
        component.Find(".worklist-revision-toggle").Click();
        component.Render(p => p.Add(x => x.Items, []));
        component.Render(p => p.Add(x => x.Items, [item]).Add(x => x.AttentionOnly, false));
        Assert.Equal("false", component.Find(".worklist-revision-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(component.FindAll(".worklist-run-link"));
    }

    [Fact]
    public async Task Active_stage_is_a_stage_count_not_time_progress_and_unknown_counts_stay_unknown()
    {
        await using var context = new BunitContext();
        var item = Item(null, Now) with { Run = new(Guid.NewGuid(), null, RunKind.ReviewDraft, RunState.Running,
            CurrentStage: "ReviewGate", ProgressPercent: 50) { LoadedStages = ["FetchPrContext", "ReviewGate", "PersistRun"] } };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [item]));
        Assert.Contains("stage 2/3", component.Markup);
        Assert.Contains("Findings unavailable", component.Markup);
        Assert.DoesNotContain("50%", component.Markup);
        Assert.DoesNotContain("0 accepted", component.Markup);
        component.Render(p => p.Add(x => x.Items, [item with { Run = item.Run with { CurrentStage = null, LoadedStages = [] } }]));
        Assert.Contains("Waiting for worker", component.Markup);
        Assert.DoesNotContain("stage 2/3", component.Markup);
    }

    [Fact]
    public async Task Empty_attention_view_has_a_clear_message()
    {
        await using var context = new BunitContext();
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [Item("new", Now)]));
        Assert.Contains("No runs need attention", component.Markup);
    }

    [Fact]
    public async Task Attention_reasons_separate_approval_from_eligibility_and_offer_read_only_targets()
    {
        await using var context = new BunitContext();
        var draft = Item("new", Now, pending: 2) with { ApprovedUnpublished = 3 };
        var failed = Item("new", Now.AddMinutes(-1)) with { Run = draft.Run with { RunId = Guid.NewGuid(), State = RunState.Failed } };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [draft, failed]));
        Assert.Contains("2 pending decisions", component.Markup);
        Assert.Contains("3 approved unpublished", component.Markup);
        Assert.DoesNotContain("Eligibility unavailable", component.Markup);
        Assert.Contains("Inspect failure", component.Markup);
        Assert.Contains(component.FindAll("a"), a => a.TextContent.Contains("Review 2 findings") && a.GetAttribute("href") == $"/dashboard/runs/{draft.Run.RunId}");
        Assert.Contains(component.FindAll("a"), a => a.TextContent.Contains("Inspect failure") && a.GetAttribute("href") == $"/dashboard/runs/{failed.Run.RunId}?section=execution");
        Assert.DoesNotContain("ready to post", component.Markup);
    }

    [Fact]
    public async Task Unknown_draft_counts_and_incomplete_execution_remain_explicit_without_false_zeroes()
    {
        await using var context = new BunitContext();
        var draft = Item("new", Now) with { PendingDecisions = null, ApprovedUnpublished = null };
        var incomplete = draft with { Run = draft.Run with { RunId = Guid.NewGuid(), State = null,
            StartedAt = Now.AddMinutes(1), CompletedAt = null, IsClaimed = true, IsIncomplete = true } };
        var component = context.Render<RunWorklist>(p => p.Add(x => x.Items, [draft, incomplete]).Add(x => x.AttentionOnly, false));
        Assert.Contains("Decisions unavailable", component.Markup);
        Assert.Contains("Publication status unavailable", component.Markup);
        Assert.Contains("Execution incomplete", component.Markup);
        Assert.Contains("Active or awaiting worker", component.Markup);
        Assert.DoesNotContain("0 pending", component.Markup);
        Assert.DoesNotContain("0 approved", component.Markup);
        Assert.DoesNotContain("ready", component.Markup);
        Assert.Empty(component.FindAll(".worklist-publication-link"));
    }

    private static RunWorklistItem Item(string? head, DateTimeOffset started, int pending = 0) => new(Key,
        new DashboardRun(Guid.NewGuid(), head, RunKind.ReviewDraft, RunState.Completed,
            StartedAt: started, CompletedAt: started.AddMinutes(1)),
        Title: "PR title", RepositoryName: "Repository", CurrentHeadSha: "new", PendingDecisions: pending, ApprovedUnpublished: 0);
}

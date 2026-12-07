using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class StageExecutionComponentTests
{
    private static readonly DateTimeOffset At = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    private static RunStatus Status(RunState state = RunState.Failed) => new(Guid.NewGuid(), new("o", "p", "r", 1), state, "private-error", At)
        { StartedAt = At, EnqueuedAt = At.AddSeconds(-2), CurrentStage = "ExecuteReasoning" };
    private static RunDiagnostics Diagnostics(RunStatus s) => new(s.RunId, "trace-correlation", ["FetchPrContext", "ExecuteReasoning", "PersistRun"],
        [new("FetchPrContext", At.AddSeconds(1), At.AddSeconds(2), 1000, "completed", null),
         new("ExecuteReasoning", At.AddSeconds(4), At.AddSeconds(6), 2000, "failed", "stage-failed"),
         new("PersistRun", At.AddSeconds(7), null, null, "failed", "journal-write-failed")],
        new(null, null, "unavailable", null, null, null, null, null, null, [], []));
    [Fact]
    public async Task Summary_leads_with_outcome_elapsed_and_recorded_usage_and_collapses_technical_metadata()
    {
        await using var c = Context();
        var s = Status() with { CompletedAt = At.AddSeconds(8) };
        var diagnostic = Diagnostics(s);
        diagnostic = diagnostic with { Stages = diagnostic.Stages.Select((stage, i) => i == 1 ? stage with { Usage = new(1200, 300, 1500) } : stage).ToArray() };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, diagnostic));
        var summary = page.Find(".execution-summary");
        Assert.Contains("Failed", summary.TextContent);
        Assert.Contains("8 s", summary.TextContent);
        Assert.Contains("1.5K tokens", summary.TextContent);
        Assert.Contains("1 of 3 recorded stages", summary.TextContent);
        Assert.DoesNotContain("Current live stage", page.Markup);
        var technical = page.Find(".execution-run-details");
        Assert.Equal("Technical details", technical.QuerySelector("summary")!.TextContent);
        Assert.False(technical.HasAttribute("open"));
        Assert.Contains(s.RunId.ToString(), technical.TextContent);
        Assert.Contains("trace-correlation", technical.TextContent);
        Assert.Contains("UTC", technical.TextContent);
        var inspector = page.Find(".execution-inspector");
        Assert.Contains("Analyze changes", inspector.TextContent);
        var details = inspector.QuerySelector("details")!;
        Assert.False(details.HasAttribute("open"));
        Assert.Contains("Exact observed duration2000 ms", details.TextContent);
        Assert.Contains("stage-failed", details.TextContent);
        Assert.Contains("Exact total tokens1,500 tokens", details.TextContent);
        Assert.DoesNotContain("Exact", inspector.QuerySelector("dl")!.TextContent);
    }

    [Fact]
    public async Task Initial_selection_and_refresh_respect_restored_and_manual_choices()
    {
        await using var c = Context();
        var s = Status();
        var diagnostic = Diagnostics(s);
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, diagnostic));
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
        page.Find("[data-stage-index='0']").Click();
        page.Render(p => p.Add(x => x.Diagnostics, diagnostic with { Stages = diagnostic.Stages.Reverse().ToArray() }));
        Assert.Equal("true", page.Find("[data-stage-index='2']").GetAttribute("aria-pressed"));
        page.Render(p => p.Add(x => x.SelectedStage, "PersistRun"));
        Assert.Equal("true", page.Find("[data-stage-index='0']").GetAttribute("aria-pressed"));
        page.Find("[data-stage-index='2']").Click();
        page.Render();
        Assert.Equal("true", page.Find("[data-stage-index='2']").GetAttribute("aria-pressed"));
        page.Render(p => p.Add(x => x.SelectedStage, (string?)null));
        page.Render(p => p.Add(x => x.SelectedStage, "PersistRun"));
        Assert.Equal("true", page.Find("[data-stage-index='0']").GetAttribute("aria-pressed"));
        var next = Status();
        page.Render(p => p.Add(x => x.Status, next).Add(x => x.Diagnostics, Diagnostics(next)).Add(x => x.SelectedStage, "PersistRun"));
        Assert.Equal("true", page.Find("[data-stage-index='2']").GetAttribute("aria-pressed"));
        next = Status(RunState.Completed);
        page.Render(p => p.Add(x => x.Status, next).Add(x => x.SelectedStage, (string?)null).Add(x => x.Diagnostics,
            Diagnostics(next) with { Stages = diagnostic.Stages.Take(2).Select(stage => stage with { Outcome = "completed" }).ToArray() }));
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task Restored_selection_waits_for_recorded_diagnostics_and_live_elapsed_is_a_recorded_snapshot()
    {
        await using var c = Context();
        var s = Status(RunState.Running) with { UpdatedAt = At.AddSeconds(9) };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.SelectedStage, "PersistRun"));
        Assert.Contains("9 s", page.Find(".execution-summary").TextContent);
        Assert.Contains("Current live stage: Analyze changes", page.Markup);
        page.Render(p => p.Add(x => x.Diagnostics, Diagnostics(s)));
        Assert.Equal("true", page.Find("[data-stage-index='2']").GetAttribute("aria-pressed"));
    }

    [Fact]
    public async Task Waterfall_keeps_chronological_order_and_shared_intermediate_ticks_after_table_sorting()
    {
        await using var c = Context();
        var s = Status();
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, Diagnostics(s)));
        Assert.Empty(page.FindAll("select[aria-label='Stage order']"));
        var ticks = page.FindAll(".execution-axis-tick");
        Assert.Equal(new[] { "0 ms", "1.5 s", "3 s", "4.5 s", "6 s" }, ticks.Select(t => t.TextContent));
        Assert.Equal(new[] { "--execution-tick:0%", "--execution-tick:25%", "--execution-tick:50%", "--execution-tick:75%", "--execution-tick:100%" }, ticks.Select(t => t.GetAttribute("style")));
        Assert.Equal(15, page.FindAll(".execution-gridline").Count);
        page.Find("button[aria-label='Show duration table']").Click();
        page.Find("select[aria-label='Stage order']").Change("duration-desc");
        Assert.Equal("1", page.Find("tbody [data-stage-index]").GetAttribute("data-stage-index"));
        page.Find("button[aria-label='Show stage timeline']").Click();
        Assert.Equal(new[] { "0", "1", "2" }, page.FindAll(".execution-timeline [data-stage-index]").Select(t => t.GetAttribute("data-stage-index")));
        Assert.Empty(page.FindAll("select[aria-label='Stage order']"));
    }

    [Theory]
    [InlineData("cancelled", "Cancelled")]
    [InlineData("skipped", "Skipped")]
    [InlineData("running", "Incomplete · partial")]
    public async Task Terminal_partial_outcomes_are_textual_and_never_inferred_from_the_plan(string outcome, string label)
    {
        await using var c = Context();
        var s = Status();
        var diagnostic = Diagnostics(s) with { Stages = [new("ExecuteReasoning", At.AddSeconds(-1), null, null, outcome, "private-error")] };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, diagnostic));
        Assert.Contains(label, page.Find("[aria-label='Stage inspector']").TextContent);
        Assert.Contains("unavailable", page.Find("[aria-label='Stage inspector']").TextContent);
        Assert.Empty(page.FindAll(".execution-bar"));
        Assert.Single(page.FindAll(".stage-diagnostic"));
        Assert.DoesNotContain("private-error", page.Markup);
        var timelineText = page.Find(".stage-diagnostic").TextContent;
        page.Find("button[aria-label='Show duration table']").Click();
        Assert.Contains(label, page.Find("tbody").TextContent);
        Assert.Contains("unavailable", page.Find("tbody").TextContent);
        Assert.Contains(label, timelineText);
    }

    [Fact]
    public async Task Timeline_has_shared_elapsed_axis_and_aligned_stage_duration_and_usage_columns()
    {
        await using var c = Context();
        var s = Status();
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, Diagnostics(s)));
        var heading = page.Find(".execution-timeline-heading");
        Assert.Contains("Stage", heading.TextContent);
        Assert.Contains("Duration", heading.TextContent);
        Assert.Contains("Tokens", heading.TextContent);
        Assert.Equal("6 s", heading.QuerySelector(".execution-axis-end")!.TextContent);
        var rows = page.FindAll(".execution-timeline button");
        Assert.All(rows, row => {
            Assert.NotNull(row.QuerySelector(".execution-stage strong"));
            Assert.NotNull(row.QuerySelector(".execution-duration"));
            Assert.NotNull(row.QuerySelector(".execution-tokens"));
        });
        Assert.Equal("completed", rows[0].GetAttribute("data-outcome"));
        Assert.Equal("failed", rows[1].GetAttribute("data-outcome"));
        Assert.Contains("margin-inline-start:66.6667%;width:33.3333%", rows[1].QuerySelector(".execution-bar")!.GetAttribute("style"));
        Assert.Contains("Timeline measurement unavailable", rows[2].TextContent);
        page.Find("[data-stage-index='1']").Click();
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
        Assert.Contains("stage-failed", page.Find("[aria-label='Stage inspector']").TextContent);
    }

    [Theory]
    [InlineData(0.5, "500 µs", "width:100%")]
    [InlineData(0, "0 ms", "width:0%")]
    public async Task Timeline_scale_preserves_submillisecond_and_zero_duration_intervals(double duration, string axis, string width)
    {
        await using var c = Context();
        var s = Status();
        var diagnostics = Diagnostics(s) with { Stages = [new("FetchPrContext", At, At.AddMilliseconds(duration), duration, "completed", null)] };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, diagnostics));
        Assert.Equal(axis, page.Find(".execution-axis-end").TextContent);
        var style = page.Find(".execution-bar").GetAttribute("style");
        Assert.Contains(width, style);
        Assert.DoesNotContain("NaN", style);
        Assert.DoesNotContain("Infinity", style);
        Assert.True(page.Find(".execution-failure-navigation").HasAttribute("hidden"));
    }

    [Fact]
    public async Task Tokens_are_visible_in_timeline_table_and_inspector_without_inventing_legacy_usage()
    {
        await using var c = Context();
        var s = Status();
        var diagnostic = Diagnostics(s);
        diagnostic = diagnostic with { Stages = diagnostic.Stages.Select((stage, i) => i == 1
            ? stage with { Usage = new(1200, 300, 1500) } : stage).ToArray() };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, diagnostic));
        Assert.Contains("Tokens: 1.5K tokens", page.FindAll(".stage-diagnostic")[1].TextContent);
        Assert.Contains("Tokens: unavailable", page.FindAll(".stage-diagnostic")[0].TextContent);
        page.Find("[data-stage-index='1']").Click();
        var inspector = page.Find("[aria-label='Stage inspector']").TextContent;
        Assert.Contains("Input tokens1.2K tokens", inspector);
        Assert.Contains("Output tokens300 tokens", inspector);
        Assert.Contains("Total tokens1.5K tokens", inspector);
        Assert.Empty(page.FindAll("[aria-label='Stage inspector'] [title]"));
        page.Find("button[aria-label='Show duration table']").Click();
        Assert.Contains("Total tokens", page.Find("thead").TextContent);
        Assert.Contains("1.5K tokens", page.FindAll("tbody tr")[1].TextContent);
        Assert.Contains("unavailable", page.FindAll("tbody tr")[0].TextContent);
    }

    private static BunitContext Context()
    {
        var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        return c;
    }

    [Fact]
    public async Task Timeline_and_table_share_measurements_and_sort_without_losing_inspector()
    {
        await using var c = Context();
        var s = Status();
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, Diagnostics(s)));
        Assert.Contains("Queue wait: 2 s", page.Markup);
        Assert.Contains("2000 ms", page.Markup);
        Assert.DoesNotContain("All times are milliseconds", page.Markup);
        Assert.DoesNotContain("Current live stage", page.Markup);
        Assert.Equal(3, page.FindAll(".stage-diagnostic").Count);
        Assert.Equal(2, page.FindAll(".execution-bar").Count);
        Assert.Equal("true", page.Find("button[aria-label='Show stage timeline']").GetAttribute("aria-pressed"));
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
        page.Find("[data-stage-index='1']").Click();
        Assert.Contains("stage-failed", page.Find("[aria-label='Stage inspector']").TextContent);
        Assert.Contains("2000 ms", page.Find("[aria-label='Stage inspector']").TextContent);
        page.Render(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, Diagnostics(s)));
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
        page.Find("button[aria-label='Show duration table']").Click();
        Assert.Equal(3, page.FindAll("tbody tr").Count);
        Assert.Equal("true", page.Find("button[aria-label='Show duration table']").GetAttribute("aria-pressed"));
        Assert.Equal("true", page.Find("[data-stage-index='1']").GetAttribute("aria-pressed"));
        page.Find("select[aria-label='Stage order']").Change("duration-desc");
        Assert.Equal("1", page.Find("tbody button[data-stage-index]").GetAttribute("data-stage-index"));
        Assert.Contains("Analyze changes", page.Find("[aria-label='Stage inspector']").TextContent);
        page.Find("button[aria-label='Next failed stage']").Click();
        Assert.Contains("journal-write-failed", page.Find("[aria-label='Stage inspector']").TextContent);
        page.Find("button[aria-label='Previous failed stage']").Click();
        Assert.Contains("stage-failed", page.Find("[aria-label='Stage inspector']").TextContent);
        page.Find("button[aria-label='Show stage timeline']").Click();
        Assert.Equal("0", page.Find("button[data-stage-index='1']").GetAttribute("tabindex"));
        Assert.Contains("not execution evidence", page.Markup);
        Assert.DoesNotContain("private-error", page.Markup);
        Assert.Contains(c.JSInterop.Invocations, i => i.Identifier == "attach");
        Assert.Contains(c.JSInterop.Invocations, i => i.Identifier == "focusSelected");
        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask());
        Assert.Contains(c.JSInterop.Invocations, i => i.Identifier == "dispose");
    }

    [Fact]
    public async Task Empty_legacy_and_run_change_do_not_invent_execution_or_failures()
    {
        await using var c = Context();
        var s = Status(RunState.Skipped) with { StartedAt = null, EnqueuedAt = null, LoadedStages = ["ReviewGate"] };
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, s));
        Assert.Contains("Durable execution history unavailable", page.Markup);
        Assert.Contains("Queue wait: unavailable", page.Markup);
        Assert.Empty(page.FindAll(".stage-diagnostic"));
        Assert.Empty(page.FindAll("[data-copy-value='trace-correlation']"));
        page.Render(p => p.Add(x => x.Status, s).Add(x => x.Diagnostics, Diagnostics(s) with { Stages = [] }));
        Assert.Contains("No recorded stage executions", page.Markup);
        Assert.True(page.Find("button[aria-label='Next failed stage']").HasAttribute("disabled"));
        var next = Status(RunState.Running);
        page.Render(p => p.Add(x => x.Status, next).Add(x => x.Diagnostics, Diagnostics(next) with {
            Stages = [new("ExecuteReasoning", At, null, null, "running", null)] }));
        Assert.Contains("Active · partial", page.Find("[aria-label='Stage inspector']").TextContent);
        Assert.Empty(page.FindAll(".execution-bar"));
        Assert.Contains(next.RunId.ToString(), page.Find("button[data-copy-kind='Run ID']").GetAttribute("data-copy-value"));
        Assert.Contains("trace-correlation", page.Find("button[data-copy-kind='Trace ID']").GetAttribute("data-copy-value"));
        Assert.NotNull(page.Find("[data-copy-feedback][role='status']"));
        page.Find("[data-stage-index='0']").Click();
        Assert.Contains("unavailable", page.Find("[aria-label='Stage inspector']").TextContent);
    }
}

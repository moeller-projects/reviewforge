using Bunit;
using Microsoft.AspNetCore.Components.Web;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class RunDiagnosticComponentsTests
{
    [Fact]
    public async Task Organization_context_shows_usage_and_escapes_repository_names()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context() with {
            OrgContext = new(3, DateTimeOffset.UtcNow, 2, 4, 1, ["Project/<script>repo</script>"])
        }));
        Assert.Contains("Organization context: searched 2 times", component.Markup);
        Assert.Contains("&lt;script&gt;", component.Markup);
        Assert.Empty(component.FindAll("script"));
    }

    [Fact]
    public async Task Execution_shows_actual_outcomes_durations_failure_codes_and_trace_separately_from_plan()
    {
        await using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var at = DateTimeOffset.UtcNow;
        var status = new RunStatus(Guid.NewGuid(), new("o", "p", "r", 1), RunState.Failed, null, at);
        var diagnostics = new RunDiagnostics(status.RunId, "trace-correlation", ["FetchPrContext", "ExecuteReasoning"],
            [new("FetchPrContext", at, at.AddMilliseconds(12.5), 12.5, "completed", null),
             new("ExecuteReasoning", at, at.AddSeconds(1), 1000, "failed", "stage-failed")], Context());
        var component = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status).Add(x => x.Diagnostics, diagnostics));
        Assert.Equal(2, component.FindAll(".stage-diagnostic").Count);
        Assert.Contains("12.5 ms", component.Markup);
        component.Find("[data-stage-index='1']").Click();
        Assert.Contains("stage-failed", component.Markup);
        Assert.Contains("trace-correlation", component.Markup);
        Assert.Contains("Planned stages", component.Markup);
        Assert.DoesNotContain("until T11", component.Markup);
    }

    [Fact]
    public async Task Legacy_execution_and_context_remain_explicitly_unavailable()
    {
        await using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var status = new RunStatus(Guid.NewGuid(), new("o", "p", "r", 1), RunState.Completed, null, DateTimeOffset.UtcNow)
            { LoadedStages = ["FetchPrContext"] };
        var execution = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status));
        Assert.Contains("Durable execution history unavailable", execution.Markup);
        Assert.Empty(execution.FindAll(".stage-diagnostic"));
        var context = c.Render<RunContextView>();
        Assert.Contains("Run context provenance unavailable", context.Markup);
    }

    [Fact]
    public async Task Context_shows_captured_provenance_summaries_and_evidence_without_raw_markup_or_synthetic_model()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context()));
        Assert.Contains("rules-v1", component.Markup);
        Assert.Contains("unavailable", component.Markup);
        Assert.Contains("&lt;script&gt;", component.Markup);
        Assert.Empty(component.FindAll("script"));
        Assert.Contains("Context missing", component.Markup);
        Assert.Contains("Criterion", component.Markup);
        Assert.Contains("truncated", component.Markup);
    }

    [Fact]
    public async Task Summary_tabs_separate_overview_criteria_questions_and_details_without_foldouts()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context()));
        Assert.Equal(4, component.FindAll("[role='tab']").Count);
        Assert.Single(component.FindAll("[role='tabpanel']:not([hidden])"));
        Assert.Contains("Verifier summary", component.Find("[role='tabpanel']:not([hidden])").TextContent);
        Assert.Empty(component.FindAll("details"));
        component.Find("[data-summary-tab='Criteria']").Click();
        var criteria = component.Find("[role='tabpanel']:not([hidden])");
        Assert.Contains("Criterion", criteria.TextContent);
        Assert.Contains("Evidence", criteria.TextContent);
        Assert.Contains("Unclear", criteria.TextContent);
        component.Find("[data-summary-tab='Questions']").Click();
        Assert.Contains("Context missing", component.Find("[role='tabpanel']:not([hidden])").TextContent);
        component.Find("[data-summary-tab='Run details']").Click();
        Assert.Contains("rules-v1", component.Find("[role='tabpanel']:not([hidden])").TextContent);
        Assert.Single(component.FindAll("[role='tabpanel']:not([hidden])"));
    }

    [Theory]
    [InlineData("ArrowRight", "Criteria")]
    [InlineData("ArrowLeft", "Run details")]
    [InlineData("End", "Run details")]
    [InlineData("Home", "Overview")]
    [InlineData("Tab", "Overview")]
    public async Task Summary_tabs_support_keyboard_navigation(string key, string expected)
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context()));
        await component.Find("[role='tab'][aria-selected='true']").KeyDownAsync(new KeyboardEventArgs { Key = key });
        Assert.Equal(expected, component.Find("[role='tab'][aria-selected='true']").GetAttribute("data-summary-tab"));
    }

    [Fact]
    public async Task Empty_summary_sections_are_explicit_instead_of_inventing_content()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context() with {
            ReviewSummary = null, VerificationSummary = null, PrSummary = null, Uncertainties = [], AcceptanceCriteria = [] }));
        Assert.Contains("No review conclusion captured", component.Markup);
        component.Find("[data-summary-tab='Criteria']").Click();
        Assert.Contains("No acceptance criteria captured", component.Find("[role='tabpanel']:not([hidden])").TextContent);
        component.Find("[data-summary-tab='Questions']").Click();
        Assert.Contains("No open questions captured", component.Find("[role='tabpanel']:not([hidden])").TextContent);
    }

    [Fact]
    public async Task Criteria_hide_met_by_default_and_show_all_is_reversible_without_changing_the_total()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context() with { AcceptanceCriteria = [
            new(42, "Already satisfied", AcStatus.Met, "Met evidence"),
            new(42, "Missing behavior", AcStatus.Unmet, "Unmet evidence"),
            new(42, "Needs investigation", AcStatus.Unclear, "Unclear evidence")] }));
        component.Find("[data-summary-tab='Criteria']").Click();
        Assert.Equal(2, component.FindAll(".acceptance-criterion").Count);
        Assert.DoesNotContain("Already satisfied", component.Markup);
        Assert.Contains("Missing behavior", component.Markup);
        Assert.Contains("Needs investigation", component.Markup);
        Assert.Contains("3", component.Find("[data-summary-tab='Criteria']").TextContent);
        var toggle = component.Find("[data-show-all-criteria]");
        Assert.Equal("false", toggle.GetAttribute("aria-pressed"));
        Assert.Equal("Show all", toggle.TextContent.Trim());
        toggle.Click();
        Assert.Equal(3, component.FindAll(".acceptance-criterion").Count);
        Assert.Contains("Met evidence", component.Markup);
        Assert.Equal("Hide met", component.Find("[data-show-all-criteria]").TextContent.Trim());
        component.Find("[data-show-all-criteria]").Click();
        Assert.Equal(2, component.FindAll(".acceptance-criterion").Count);
    }

    [Fact]
    public async Task All_met_criteria_explain_the_default_empty_list_and_remain_available()
    {
        await using var c = new BunitContext();
        var component = c.Render<RunContextView>(p => p.Add(x => x.Context, Context() with {
            AcceptanceCriteria = [new(42, "Satisfied", AcStatus.Met, "Evidence")] }));
        component.Find("[data-summary-tab='Criteria']").Click();
        Assert.Empty(component.FindAll(".acceptance-criterion"));
        Assert.Contains("All captured criteria are met", component.Markup);
        component.Find("[data-show-all-criteria]").Click();
        Assert.Single(component.FindAll(".acceptance-criterion"));
        Assert.DoesNotContain("All captured criteria are met", component.Markup);
        component.Render(p => p.Add(x => x.Context, Context() with { AcceptanceCriteria = [] }));
        Assert.Empty(component.FindAll("[data-show-all-criteria]"));
    }

    private static RunContextDiagnostic Context() => new("rules-v1", "agentic", "unavailable", "head", "base", 2,
        "<script>summary</script>", "Verifier summary", "PR summary", [new("Topic", "Context missing", "Evidence")],
        [new(42, "Criterion", AcStatus.Unclear, "Evidence")], 1, true);
}

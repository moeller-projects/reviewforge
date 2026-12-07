using System.Globalization;
using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class TokenCostPresentationTests
{
    [Theory]
    [InlineData(0L, 0L, "1", "0", "$0.0000")]
    [InlineData(1L, 0L, "1", "2", "Less than $0.0001")]
    [InlineData(1000000L, 0L, "1.23456", "2", "$1.2346")]
    [InlineData(1000L, 100L, "2", "8", "$0.0028")]
    [InlineData(null, 100L, "2", "8", "Cost unavailable")]
    [InlineData(1000L, null, "2", "8", "Cost unavailable")]
    [InlineData(-1L, 100L, "2", "8", "Cost unavailable")]
    [InlineData(1000L, -1L, "2", "8", "Cost unavailable")]
    [InlineData(1000L, 100L, null, "8", "Cost unavailable")]
    [InlineData(1000L, 100L, "2", null, "Cost unavailable")]
    [InlineData(1000L, 100L, "-2", "8", "Cost unavailable")]
    [InlineData(1000L, 100L, "2", "-8", "Cost unavailable")]
    [InlineData(long.MaxValue, long.MaxValue, "79228162514264337593543950335", "1", "Cost unavailable")]
    public void Estimates_use_supplied_rates_and_keep_missing_zero_and_invalid_values_distinct(
        long? input, long? output, string? inputRate, string? outputRate, string expected)
    {
        using var c = new BunitContext();
        var view = c.Render<TokenCostView>(p => p.Add(x => x.Usages, new TokenUsageDiagnostic?[] { new(input, output, null) })
            .Add(x => x.InputRate, Rate(inputRate)).Add(x => x.OutputRate, Rate(outputRate)));
        Assert.Contains(expected, view.Markup);
    }

    [Fact]
    public void Run_estimate_labels_its_priced_subset_and_never_uses_total_tokens_as_input()
    {
        using var c = new BunitContext();
        var view = c.Render<TokenCostView>(p => p.Add(x => x.Usages, new TokenUsageDiagnostic?[] {
            new(1000, 100, 1100), null, new(null, null, 5000) })
            .Add(x => x.InputRate, 2m).Add(x => x.OutputRate, 8m).Add(x => x.Details, true));
        Assert.Contains("$0.0028", view.Markup);
        Assert.Contains("1 of 3 recorded stages", view.Markup);
        Assert.Contains("not a bill", view.Markup);
        Assert.DoesNotContain("models.dev", view.Markup);
    }

    [Fact]
    public void Empty_usage_is_unavailable_not_free()
    {
        using var c = new BunitContext();
        var view = c.Render<TokenCostView>(p => p.Add(x => x.InputRate, 0m).Add(x => x.OutputRate, 0m));
        Assert.Contains("Cost unavailable", view.Markup);
        Assert.DoesNotContain("$0.0000", view.Markup);
    }

    [Fact]
    public void Large_stage_counts_are_priced_without_overflowing_a_long_token_sum()
    {
        using var c = new BunitContext();
        var view = c.Render<TokenCostView>(p => p.Add(x => x.Usages, new TokenUsageDiagnostic?[] {
            new(long.MaxValue, 0, null), new(long.MaxValue, 0, null) })
            .Add(x => x.InputRate, 1m).Add(x => x.OutputRate, 0m));
        Assert.DoesNotContain("Cost unavailable", view.Markup);
        Assert.Contains("$18446744073709.5516", view.Markup);
    }

    [Fact]
    public void Execution_page_reprices_existing_usage_without_mutating_diagnostics_or_preserving_manual_overrides_across_runs()
    {
        using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var now = DateTimeOffset.UtcNow;
        var status = new RunStatus(Guid.NewGuid(), new("org", "project", "repo", 1), RunState.Completed, null, now) { StartedAt = now };
        var diagnostics = new RunDiagnostics(status.RunId, null, [], [
            new("ExecuteReasoning", now, now.AddSeconds(1), 1000, "completed", null, new(1000, 100, 1100)),
            new("VerifyFindings", now.AddSeconds(1), now.AddSeconds(2), 1000, "completed", null, new(1000, 100, 1100))],
            new(null, null, "unavailable", null, null, null, null, null, null, [], []));
        var original = System.Text.Json.JsonSerializer.Serialize(diagnostics);
        var view = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status).Add(x => x.Diagnostics, diagnostics));
        Assert.Contains("Cost unavailable", view.Find(".execution-summary").TextContent);
        view.Find("input[aria-label='Input USD per 1M tokens']").Change("2");
        view.Find("input[aria-label='Output USD per 1M tokens']").Change("8");
        Assert.Equal("$0.0056", view.Find(".execution-summary .token-cost strong").TextContent);
        Assert.Equal("$0.0028", view.Find(".execution-inspector .token-cost strong").TextContent);
        view.Find("input[aria-label='Input USD per 1M tokens']").Change("4");
        view.Render(p => p.Add(x => x.Diagnostics, diagnostics));
        Assert.Equal("$0.0096", view.Find(".execution-summary .token-cost strong").TextContent);
        view.Find("button[aria-label='Show duration table']").Click();
        Assert.All(view.FindAll("tbody .token-cost strong"), cost => Assert.Equal("$0.0048", cost.TextContent));
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(diagnostics));
        view.Render(p => p.Add(x => x.Status, status with { RunId = Guid.NewGuid() }));
        Assert.Contains("Cost unavailable", view.Find(".execution-summary").TextContent);
        Assert.Equal("", view.Find("input[aria-label='Input USD per 1M tokens']").GetAttribute("value") ?? "");
    }

    [Fact]
    public void Execution_offers_a_browser_model_picker_and_explicit_public_price_refresh()
    {
        using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var status = new RunStatus(Guid.NewGuid(), new("org", "project", "repo", 1), RunState.Completed, null, DateTimeOffset.UtcNow);
        var view = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status));
        Assert.Equal("Manual rates", view.Find("select[aria-label='Price model'] option").TextContent);
        Assert.Contains("Load model prices", view.Find(".token-cost-settings").TextContent);
    }

    private static decimal? Rate(string? value) => value is null ? null : decimal.Parse(value, CultureInfo.InvariantCulture);
}

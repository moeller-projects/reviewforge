using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class TokenPricePickerTests
{
    private static TokenPricePicker.PriceState Cached(string selected = "gpt-test") => new(
        [new("gpt-test", 2m, 8m)], selected, "2026-01-01T00:00:00.000Z", null);

    private static BunitJSInterop Prepare(BunitContext c, TokenPricePicker.PriceState? state)
    {
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var controller = c.JSInterop.SetupModule("./dashboard-prices.js").SetupModule(call => call.Identifier == "create");
        controller.Setup<TokenPricePicker.PriceState?>("read").SetResult(state);
        return controller;
    }

    [Fact]
    public void Cached_model_prefills_the_run_estimate_and_restores_for_another_run_without_a_fetch()
    {
        using var c = new BunitContext();
        var controller = Prepare(c, Cached());
        var now = DateTimeOffset.UtcNow;
        var status = new RunStatus(Guid.NewGuid(), new("o", "p", "r", 1), RunState.Completed, null, now) { StartedAt = now };
        var diagnostics = new RunDiagnostics(status.RunId, null, [], [new("ExecuteReasoning", now, now.AddSeconds(1), 1000, "completed", null, new(1000, 100, 1100))],
            new(null, null, "unavailable", null, null, null, null, null, null, [], []));
        var view = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status).Add(x => x.Diagnostics, diagnostics));
        view.WaitForAssertion(() => Assert.Equal("$0.0028", view.Find(".execution-summary .token-cost strong").TextContent));
        Assert.Equal("gpt-test", view.Find("select[aria-label='Price model']").GetAttribute("value"));
        Assert.Contains("2026-01-01 00:00:00Z", view.Markup);
        view.Render(p => p.Add(x => x.Status, status with { RunId = Guid.NewGuid() }));
        view.WaitForAssertion(() => Assert.Equal("$0.0028", view.Find(".execution-summary .token-cost strong").TextContent));
        Assert.DoesNotContain(controller.Invocations, i => i.Identifier == "refresh");
    }

    [Fact]
    public void Model_selection_prefills_both_rates_and_manual_edits_clear_the_saved_model()
    {
        using var c = new BunitContext();
        var controller = Prepare(c, Cached(""));
        controller.Setup<TokenPricePicker.PriceState?>("select", call => Equals(call.Arguments[0], "gpt-test")).SetResult(Cached());
        controller.Setup<TokenPricePicker.PriceState?>("select", call => Equals(call.Arguments[0], "")).SetResult(Cached(""));
        var rates = new List<(decimal? Input, decimal? Output)>();
        var view = c.Render<TokenPricePicker>(p => p.Add(x => x.RatesChanged, value => rates.Add(value)));
        view.Find("select").Change("gpt-test");
        Assert.Equal((2m, 8m), rates.Last());
        Assert.Equal("2", view.Find("input[aria-label='Input USD per 1M tokens']").GetAttribute("value"));
        view.Find("input[aria-label='Input USD per 1M tokens']").Change("3");
        Assert.Equal((3m, 8m), rates.Last());
        Assert.Equal("", view.Find("select").GetAttribute("value"));
        Assert.Equal("", controller.Invocations.Last(i => i.Identifier == "select").Arguments[0]);
    }

    [Fact]
    public void Refresh_reprices_the_selected_model_and_missing_model_clears_old_rates()
    {
        using var c = new BunitContext();
        var controller = Prepare(c, Cached());
        var refresh = controller.Setup<TokenPricePicker.PriceState?>("refresh");
        refresh.SetResult(Cached() with { Models = [new("gpt-test", 3m, 9m)] });
        var rates = new List<(decimal? Input, decimal? Output)>();
        var view = c.Render<TokenPricePicker>(p => p.Add(x => x.RatesChanged, value => rates.Add(value)));
        view.Find("button").Click();
        Assert.Equal((3m, 9m), rates.Last());
        refresh.SetResult(new([new("replacement", 1m, 2m)], "", "2026-01-01T00:00:00.000Z", "Saved model no longer available."));
        view.Find("button").Click();
        Assert.Equal(((decimal?)null, (decimal?)null), rates.Last());
        Assert.Contains("no longer available", view.Markup);
        Assert.Equal("", view.Find("input[aria-label='Input USD per 1M tokens']").GetAttribute("value") ?? "");
    }

    [Fact]
    public void Interop_failures_keep_existing_rates_and_do_not_break_manual_input()
    {
        using var c = new BunitContext();
        var controller = Prepare(c, Cached());
        controller.Setup<TokenPricePicker.PriceState?>("refresh").SetException(new JSException("private error"));
        controller.Setup<TokenPricePicker.PriceState?>("select", _ => true).SetException(new JSException("private error"));
        var rates = new List<(decimal? Input, decimal? Output)>();
        var view = c.Render<TokenPricePicker>(p => p.Add(x => x.RatesChanged, value => rates.Add(value)));
        view.Find("button").Click();
        Assert.Contains("Existing rates kept", view.Markup);
        Assert.Equal((2m, 8m), rates.Last());
        view.Find("select").Change("gpt-test");
        Assert.Contains("Could not remember", view.Markup);
        view.Find("input[aria-label='Input USD per 1M tokens']").Change("4");
        Assert.Equal((4m, 8m), rates.Last());
        Assert.DoesNotContain("private error", view.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_initialization_leaves_manual_rates_usable(bool disconnected)
    {
        using var c = new BunitContext();
        var controller = Prepare(c, null);
        controller.Setup<TokenPricePicker.PriceState?>("read").SetException<Exception>(disconnected ? new JSDisconnectedException("closed") : new JSException("private error"));
        var view = c.Render<TokenPricePicker>();
        Assert.False(view.Find("input").HasAttribute("disabled"));
        view.Find("input[aria-label='Input USD per 1M tokens']").Change("4");
        Assert.DoesNotContain("private error", view.Markup);
    }

    [Fact]
    public async Task Disposal_retires_pending_refresh_without_a_late_rate_callback()
    {
        using var c = new BunitContext();
        var controller = Prepare(c, Cached(""));
        var refresh = controller.Setup<TokenPricePicker.PriceState?>("refresh");
        var rates = new List<(decimal? Input, decimal? Output)>();
        var view = c.Render<TokenPricePicker>(p => p.Add(x => x.RatesChanged, value => rates.Add(value)));
        var pending = view.Find("button").ClickAsync(new MouseEventArgs());
        view.WaitForAssertion(() => Assert.True(view.Find("button").HasAttribute("disabled")));
        await view.InvokeAsync(() => view.Instance.DisposeAsync().AsTask());
        refresh.SetResult(Cached());
        await pending;
        Assert.Empty(rates);
        Assert.Contains(controller.Invocations, i => i.Identifier == "dispose");
    }
}

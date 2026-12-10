using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DiscoveryRecoverySummaryTests
{
    [Fact]
    public async Task Missing_snapshot_is_explicit_and_has_no_actions()
    {
        await using var context = new BunitContext();
        var component = context.Render<DiscoveryRecoverySummary>();
        Assert.Contains("No completed discovery sweep", component.Markup);
        Assert.Contains("unavailable after restart", component.Markup);
        Assert.Empty(component.FindAll("button, form, a"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task Completed_snapshot_separates_recovery_from_new_reviews_and_labels_time(int remaining)
    {
        await using var context = new BunitContext();
        var summary = new DiscoverySweepSummary(new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            4, 5, 6, 7, 8, 9, 10, 11,
            [new(new PrKey("org", "project", "<repo>", 42), "failed", 1, 2, 3, 4)], remaining);
        var component = context.Render<DiscoveryRecoverySummary>(p => p.Add(x => x.Summary, summary));
        Assert.Contains("2026-01-01 12:00:00 UTC", component.Markup);
        Assert.Contains("New-review outcomes: 4 enqueued · 5 skipped", component.Markup);
        Assert.Contains("6 posted · 7 observed · 8 confirmed · 9 unresolved · 10 busy · 11 failed", component.Markup);
        Assert.Contains("not new reviews", component.Markup);
        Assert.Contains("PR #42", component.Markup);
        Assert.DoesNotContain("<repo>", component.Markup);
        Assert.Contains("Resolve push", component.Markup);
        Assert.Contains("failed", component.Markup);
        Assert.Contains("1 posted · 2 observed · 3 confirmed · 4 unresolved", component.Markup);
        Assert.Equal(remaining > 0, component.Markup.Contains("2 more recovery results"));
        Assert.Empty(component.FindAll("button, form, a"));
    }
}

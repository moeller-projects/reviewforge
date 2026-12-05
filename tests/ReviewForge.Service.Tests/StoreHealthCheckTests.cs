using Microsoft.Extensions.Diagnostics.HealthChecks;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public class StoreHealthCheckTests
{
    private static readonly HealthCheckContext Ctx = new();

    [Fact]
    public async Task Reports_healthy_when_store_is_reachable()
    {
        var check = new StoreHealthCheck(new FakeFindingStore());

        var result = await check.CheckHealthAsync(Ctx, TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task Reports_unhealthy_when_store_throws()
    {
        var check = new StoreHealthCheck(new FakeFindingStore
        {
            ThrowOnPing = new InvalidOperationException("db down"),
        });

        var result = await check.CheckHealthAsync(Ctx, TestContext.Current.CancellationToken);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }
}

using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class PersistenceStartupTests
{
    [Fact]
    public async Task Host_awaits_explicit_initializer_even_without_workers()
    {
        await using var host = new ReviewForgeFactory().WithoutWorkers();
        var response = await host.CreateClient().GetAsync("/alive", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, host.Persistence.Calls);
    }

    [Fact]
    public async Task Initializer_uses_the_cancellable_host_lifecycle_before_workers()
    {
        using var environment = new EnvironmentVariableScope();
        environment.Set("servicesStartConcurrently", "true");
        await using var host = new ReviewForgeFactory();
        using var client = host.CreateClient();
        Assert.False(host.Services.GetRequiredService<IOptions<Microsoft.Extensions.Hosting.HostOptions>>().Value.ServicesStartConcurrently);
        var services = host.Services.GetServices<IHostedService>().ToArray();
        var initializer = Array.FindIndex(services, service => service.GetType().Name == "PersistenceStartupTask");
        Assert.True(initializer >= 0);
        Assert.IsType<WorkspaceStartupTask>(services[initializer - 1]);
        Assert.True(initializer < Array.FindIndex(services, service => service is ReviewWorker));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => services[initializer].StartAsync(cancelled.Token));
        Assert.Equal(2, host.Persistence.Calls);
    }

    [Fact]
    public async Task Initialization_failure_stops_startup()
    {
        await using var host = new ReviewForgeFactory().WithoutWorkers();
        host.Persistence.ThrowOnInitialize = true;
        Assert.Throws<InvalidOperationException>(() => host.CreateClient());
        Assert.Equal(1, host.Persistence.Calls);
    }
}

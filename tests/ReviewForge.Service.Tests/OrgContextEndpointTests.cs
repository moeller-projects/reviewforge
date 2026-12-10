using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class OrgContextEndpointTests
{
    [Fact]
    public async Task Enabled_health_exposes_optional_manifest_details_without_failing_readiness()
    {
        using var environment = new EnvironmentVariableScope();
        environment.Set("OrgContext__Enabled", "true");
        environment.Set("OrgContext__ToolsEnabled", "false");
        using var root = new ReviewForgeFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProcessRunner>();
            services.AddSingleton<IProcessRunner>(new FakeProcessRunner { Result = new(0, "ripgrep", "", false) });
            services.RemoveAll<IRepositoryCatalog>();
            services.AddSingleton<IRepositoryCatalog>(new FakeRepositoryCatalog());
        }));
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var org = json.RootElement.GetProperty("checks").GetProperty("org-context");
        Assert.Equal("Healthy", org.GetProperty("status").GetString());
        Assert.Equal(0, org.GetProperty("data").GetProperty("synced").GetInt32());
        Assert.Equal(0, org.GetProperty("data").GetProperty("stale").GetInt32());
    }
}

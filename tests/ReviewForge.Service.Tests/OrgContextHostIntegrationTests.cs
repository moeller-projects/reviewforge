using System.ComponentModel;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class OrgContextHostIntegrationTests
{
    [Fact]
    public async Task Disabled_host_never_probes_executable()
    {
        using var environment = new EnvironmentVariableScope();
        environment.Set("OrgContext__Enabled", "false");
        environment.Set("OrgContext__ToolsEnabled", "false");
        var runner = new FakeProcessRunner { ThrowOnRun = new Win32Exception("must not run") };
        using var root = new ReviewForgeFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProcessRunner>();
            services.AddSingleton<IProcessRunner>(runner);
        }));
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Empty(runner.Calls);
        Assert.Null(factory.Services.GetService<IRepositoryCatalog>());
    }

    [Fact]
    public void Enabled_host_fails_startup_when_executable_is_missing()
    {
        using var environment = new EnvironmentVariableScope();
        environment.Set("OrgContext__Enabled", "true");
        environment.Set("OrgContext__ToolsEnabled", "false");
        var runner = new FakeProcessRunner { ThrowOnRun = new Win32Exception("secret diagnostic") };
        using var root = new ReviewForgeFactory();
        using var factory = root.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IProcessRunner>();
            services.AddSingleton<IProcessRunner>(runner);
            services.RemoveAll<IRepositoryCatalog>();
            services.AddSingleton<IRepositoryCatalog>(new FakeRepositoryCatalog());
        }));
        var error = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("OrgContext requires ripgrep", error.ToString());
        Assert.DoesNotContain("secret diagnostic", error.ToString());
        Assert.Single(runner.Calls);
    }
}

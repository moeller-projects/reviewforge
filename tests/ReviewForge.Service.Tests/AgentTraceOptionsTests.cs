using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Filesystem;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class AgentTraceOptionsTests
{
    private static IReadOnlyList<ValidationResult> Validate(AgentTraceOptions options)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(options, new(options), results, validateAllProperties: true);
        return results;
    }

    [Fact]
    public void Defaults_are_disabled_and_bounded()
    {
        var options = new AgentTraceOptions();
        Assert.False(options.Enabled);
        Assert.Null(options.Directory);
        Assert.Equal(8 * 1024 * 1024, options.MaxPassBytes);
        Assert.Equal(256 * 1024 * 1024, options.MaxTotalBytes);
        Assert.Equal(3, options.RetentionDays);
        Assert.Empty(Validate(options));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("relative")]
    [InlineData("pass-small")]
    [InlineData("pass-large")]
    [InlineData("total-small")]
    [InlineData("total-large")]
    [InlineData("retention-small")]
    [InlineData("retention-large")]
    public void Rejects_invalid_enabled_configuration(string scenario)
    {
        var options = new AgentTraceOptions { Enabled = true, Directory = Path.Combine(Path.GetTempPath(), "traces") };
        options = scenario switch
        {
            "missing" => options with { Directory = null },
            "relative" => options with { Directory = "relative/traces" },
            "pass-small" => options with { MaxPassBytes = 1 },
            "pass-large" => options with { MaxPassBytes = 65L * 1024 * 1024 },
            "total-small" => options with { MaxTotalBytes = 1 },
            "total-large" => options with { MaxTotalBytes = 11L * 1024 * 1024 * 1024 },
            "retention-small" => options with { RetentionDays = 0 },
            _ => options with { RetentionDays = 31 },
        };
        Assert.NotEmpty(Validate(options));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registration_does_not_touch_filesystem_and_only_enabled_trace_has_writer(bool enabled)
    {
        var path = Path.Combine(Path.GetTempPath(), "reviewforge-trace-options-" + Guid.NewGuid().ToString("N"));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AgentTrace:Enabled"] = enabled.ToString(), ["AgentTrace:Directory"] = path,
            ["Ado:OrgUrl"] = "https://dev.azure.com/org", ["Ado:Project"] = "project",
            ["Reasoning:Provider"] = "openai", ["Reasoning:Models:Full:Model"] = "model",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration);
        using var provider = services.BuildServiceProvider();
        Assert.Equal(enabled, provider.GetRequiredService<IOptions<AgentTraceOptions>>().Value.Enabled);
        var writer = provider.GetService<IAgentTraceWriter>();
        if (enabled) Assert.IsType<FileAgentTraceWriter>(writer);
        else Assert.Null(writer);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task Startup_rejects_workspace_and_content_directories_before_creating_them()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-trace-startup-" + Guid.NewGuid().ToString("N"));
        foreach (var target in new[] { Path.Combine(root, "work", "traces"), Path.Combine(root, "app", "traces"), root })
        {
            var writer = new FileAgentTraceWriter(target);
            var task = new AgentTraceStartupTask(writer, Options.Create(new WorkspaceOptions { WorkDir = Path.Combine(root, "work") }),
                new TestEnvironment { ContentRootPath = Path.Combine(root, "app") },
                Options.Create(new AgentTraceOptions { Enabled = true, Directory = target }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => task.StartAsync(CancellationToken.None));
            Assert.False(Directory.Exists(target));
        }
    }

    [Fact]
    public async Task Startup_initializes_a_separate_private_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-trace-startup-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "traces");
        try
        {
            var writer = new FileAgentTraceWriter(target);
            var task = new AgentTraceStartupTask(writer, Options.Create(new WorkspaceOptions { WorkDir = Path.Combine(root, "work") }),
                new TestEnvironment { ContentRootPath = Path.Combine(root, "app") },
                Options.Create(new AgentTraceOptions { Enabled = true, Directory = target }));
            await task.StartAsync(CancellationToken.None);
            await task.StopAsync(CancellationToken.None);
            Assert.True(Directory.Exists(target));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Startup_rejects_linked_forbidden_roots_even_when_trace_uses_the_physical_path()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-trace-alias-" + Guid.NewGuid().ToString("N"));
        var physical = Path.Combine(root, "physical");
        var alias = Path.Combine(root, "alias");
        Directory.CreateDirectory(physical);
        try
        {
            try { Directory.CreateSymbolicLink(alias, physical); }
            catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException or IOException) { return; }
            var target = Path.Combine(physical, "traces");
            foreach (var linked in new[] { "workspace", "content" })
            {
                var task = new AgentTraceStartupTask(new FileAgentTraceWriter(target),
                    Options.Create(new WorkspaceOptions { WorkDir = linked == "workspace" ? alias : Path.Combine(root, "work") }),
                    new TestEnvironment { ContentRootPath = linked == "content" ? Path.Combine(alias, "app") : Path.Combine(root, "app") },
                    Options.Create(new AgentTraceOptions { Enabled = true, Directory = target }));
                await Assert.ThrowsAsync<InvalidOperationException>(() => task.StartAsync(CancellationToken.None));
                Assert.False(Directory.Exists(target));
            }
        }
        finally
        {
            if (Directory.Exists(alias)) Directory.Delete(alias);
            Directory.Delete(root, true);
        }
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "ReviewForge.Tests";
        public string ContentRootPath { get; set; } = "";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
            = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}

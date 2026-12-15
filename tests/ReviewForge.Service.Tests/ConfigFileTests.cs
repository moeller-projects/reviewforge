using LukasMoeller.Configuration.Toml;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Pipeline;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class ConfigFileTests
{
    [Fact]
    public void Minimal_shipped_config_keeps_policy_and_uses_defaults_for_omitted_budgets()
    {
        var configuration = ShippedConfiguration().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration);
        using var provider = services.BuildServiceProvider();

        var review = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;
        Assert.Equal(150_000, review.MaxContextTokens);
        Assert.Equal(30, review.MaxIterations);
        Assert.Equal(200_000, review.MaxDiffChars);
        Assert.Equal(40_000, review.MaxDiffCharsPerFile);
        Assert.Equal(4 * 1024 * 1024, review.MaxDiffBytes);
        Assert.Equal(256 * 1024, review.MaxDiffBytesPerFile);
        Assert.Equal(10_000, review.GrepMaxMs);
        Assert.Equal(200_000, review.GrepMaxLines);
        Assert.True(review.IncludeSuggestedFix);
        Assert.False(review.AgentDebugLogging);
        Assert.False(review.Enrichment.SymbolUsageEnabled);

        var verification = provider.GetRequiredService<IOptions<VerifyFindingsOptions>>().Value;
        Assert.False(verification.Enabled);
        Assert.Equal(20, verification.ContextLines);
        Assert.Equal(600, verification.TimeoutSeconds);
        Assert.Equal(100_000, verification.MaxPromptChars);
        Assert.False(provider.GetRequiredService<IOptions<ResolveOptions>>().Value.Enabled);
        Assert.False(provider.GetRequiredService<IOptions<AutoFixOptions>>().Value.Enabled);
        Assert.False(provider.GetRequiredService<IOptions<ApiDocsOptions>>().Value.Enabled);

        Assert.Equal(4, provider.GetRequiredService<IOptions<HostOptions>>().Value.WorkerCount);
        var git = provider.GetRequiredService<IOptions<GitOptions>>().Value;
        Assert.Equal(4, git.MaxConcurrency);
        Assert.True(git.TargetedFetchEnabled);
        var discovery = provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value;
        Assert.Equal(TimeSpan.FromMinutes(15), discovery.SweepInterval);
        Assert.Equal(["main", "develop"], discovery.TargetBranches);
        Assert.Equal(["00000000-0000-0000-0000-000000000000"], discovery.Creators);
        Assert.False(discovery.AllowAllCreators);
    }

    [Fact]
    public void Omitted_budgets_still_support_toml_environment_and_command_line_overrides()
    {
        var directory = Path.Combine(Path.GetTempPath(), "reviewforge-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var file = Path.Combine(directory, "override.toml");
            File.WriteAllText(file, """
                [Review]
                MaxIterations = 41
                MaxDiffChars = 123456
                [VerifyFindings]
                MaxPromptChars = 32000
                """);
            using var environment = new EnvironmentVariableScope();
            environment.Set("REVIEWFORGE_CONFIG_TEST_Review__MaxIterations", "42");
            environment.Set("REVIEWFORGE_CONFIG_TEST_Review__GrepMaxLines", "12345");
            environment.Set("REVIEWFORGE_CONFIG_TEST_VerifyFindings__MaxPromptChars", "48000");
            var configuration = ShippedConfiguration()
                .AddTomlFile(file, optional: false)
                .AddEnvironmentVariables("REVIEWFORGE_CONFIG_TEST_")
                .AddCommandLine(["--Review:MaxIterations", "43"])
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(configuration);
            using var provider = services.BuildServiceProvider();

            var review = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;
            Assert.Equal(43, review.MaxIterations);
            Assert.Equal(123456, review.MaxDiffChars);
            Assert.Equal(12345, review.GrepMaxLines);
            Assert.Equal(48000, provider.GetRequiredService<IOptions<VerifyFindingsOptions>>().Value.MaxPromptChars);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void Indexed_environment_override_does_not_clear_other_commenter_ids()
    {
        using var environment = new EnvironmentVariableScope();
        environment.Set("REVIEWFORGE_CONFIG_TEST_Resolve__AllowedCommenters__0", "replacement");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Resolve:AllowedCommenters:0"] = "first",
                ["Resolve:AllowedCommenters:1"] = "second",
            })
            .AddEnvironmentVariables("REVIEWFORGE_CONFIG_TEST_")
            .Build();

        var options = configuration.GetSection(ResolveOptions.SectionName).Get<ResolveOptions>()!;

        Assert.Equal(["replacement", "second"], options.AllowedCommenters);
    }

    private static IConfigurationBuilder ShippedConfiguration()
        => new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddTomlFile("config.toml", optional: false);
}

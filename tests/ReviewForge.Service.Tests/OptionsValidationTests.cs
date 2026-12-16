using LukasMoeller.Configuration.Toml;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Infrastructure.Ado;
using ReviewForge.Infrastructure.Chat;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public class OptionsValidationTests
{
    private static ServiceProvider Build(params (string Key, string Value)[] config)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(new ConfigurationBuilder()
            .AddInMemoryCollection(config.ToDictionary(c => c.Key, c => (string?)c.Value))
            .Build());
        return services.BuildServiceProvider();
    }

    private static (string, string)[] ValidConfig() =>
    [
        ("Ado:OrgUrl", "https://dev.azure.com/your-org"),
        ("Ado:Project", "Your.Project"),
        ("Reasoning:Provider", "openai"),
        ("Reasoning:Models:Full:Model", "gpt-5"),
        ("Workspace:WorkDir", Path.Combine(Path.GetTempPath(), "reviewforge-optval-" + Guid.NewGuid().ToString("N"))),
    ];

    private static (string, string)[] With(ICollection<(string, string)> baseConfig, params (string Key, string Value)[] overrides)
        => [.. baseConfig.Where(b => overrides.All(o => o.Key != b.Item1)), .. overrides];

    [Fact]
    public void Valid_config_resolves_all_options()
    {
        using var provider = Build([.. ValidConfig()]);

        Assert.NotNull(provider.GetRequiredService<IOptions<AdoOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<WorkspaceOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<ReviewOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<GitOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<HostOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value);
        Assert.NotNull(provider.GetRequiredService<IOptions<ApiDocsOptions>>().Value);
    }

    [Fact]
    public void Production_queue_defaults_to_durable_sqlite()
    {
        using var provider = Build([.. ValidConfig()]);

        Assert.IsType<SqliteReviewQueue>(provider.GetRequiredService<IReviewQueue>());
    }

    [Fact]
    public void Shipped_verification_limits_match_option_defaults()
    {
        var defaults = new VerifyFindingsOptions();
        var configuration = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddTomlFile("config.toml", optional: false).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration);
        using var provider = services.BuildServiceProvider();
        var shipped = provider.GetRequiredService<IOptions<VerifyFindingsOptions>>().Value;

        Assert.Equal(25, defaults.MaxToolRounds);
        Assert.Equal(defaults.MaxToolRounds, shipped.MaxToolRounds);
    }

    [Fact]
    public void Computed_concurrency_defaults_are_resolved_in_options()
    {
        using var provider = Build([.. ValidConfig()]);

        var host = provider.GetRequiredService<IOptions<HostOptions>>().Value;
        var git = provider.GetRequiredService<IOptions<GitOptions>>().Value;
        var chat = provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value;

        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 2, 2, 8), host.WorkerCount);
        Assert.Equal(Math.Clamp(Environment.ProcessorCount / 2, 2, 4), git.MaxConcurrency);
        Assert.Equal(host.WorkerCount * 2, chat.MaxConcurrentRequests);
    }

    [Fact]
    public void Review_options_bind_grep_budgets_and_symbol_usage()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Review:GrepMaxMs", "1234"),
            ("Review:GrepMaxLines", "5678"),
            ("Review:Enrichment:SymbolUsageEnabled", "true"))]);

        var options = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;

        Assert.Equal(1234, options.GrepMaxMs);
        Assert.Equal(5678, options.GrepMaxLines);
        Assert.True(options.Enrichment.SymbolUsageEnabled);
        Assert.IsType<SymbolUsageEnricher>(provider.GetRequiredService<IContextEnricher>());
    }

    [Fact]
    public void Review_summary_is_published_by_default()
    {
        using var provider = Build([.. ValidConfig()]);

        Assert.True(provider.GetRequiredService<IOptions<ReviewOptions>>().Value.PublishSummary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Review_options_bind_summary_publication(bool publish)
    {
        using var provider = Build([.. With(ValidConfig(), ("Review:PublishSummary", publish.ToString()))]);

        Assert.Equal(publish, provider.GetRequiredService<IOptions<ReviewOptions>>().Value.PublishSummary);
    }

    [Fact]
    public void Suggested_fix_prose_is_included_by_default()
    {
        using var provider = Build([.. ValidConfig()]);

        Assert.True(provider.GetRequiredService<IOptions<ReviewOptions>>().Value.IncludeSuggestedFix);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Review_options_bind_suggested_fix_visibility(bool include)
    {
        using var provider = Build([.. With(ValidConfig(), ("Review:IncludeSuggestedFix", include.ToString()))]);

        Assert.Equal(include, provider.GetRequiredService<IOptions<ReviewOptions>>().Value.IncludeSuggestedFix);
    }

    [Fact]
    public void Legacy_review_keys_do_not_override_new_defaults()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(new ConfigurationBuilder()
            .AddInMemoryCollection(With(ValidConfig(),
                ("RepoReadTools:GrepMaxMs", "1"),
                ("RepoReadTools:GrepMaxLines", "2"),
                ("Review:Sharding:Enabled", "true"))
                .ToDictionary(c => c.Item1, c => (string?)c.Item2))
            .Build());
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;

        Assert.Equal(10_000, options.GrepMaxMs);
        Assert.Equal(200_000, options.GrepMaxLines);
    }

    [Fact]
    public void Legacy_reviewforge_section_is_not_an_alias()
    {
        using var provider = Build([.. With(ValidConfig(), ("ReviewForge:CleanRunVote", "Approved"))]);

        Assert.Equal("NoResponse", provider.GetRequiredService<IOptions<ReviewOptions>>().Value.CleanRunVote);
    }

    [Fact]
    public void Workspace_section_binds_work_directory()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "reviewforge-workspace-" + Guid.NewGuid().ToString("N"));
        using var provider = Build([.. With(ValidConfig(), ("Workspace:WorkDir", workDir))]);

        Assert.Equal(workDir, provider.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir);
    }

    [Fact]
    public void Pull_request_source_is_registered_as_singleton()
    {
        var previousPat = Environment.GetEnvironmentVariable("REVIEWFORGE_ADO_PAT");
        Environment.SetEnvironmentVariable("REVIEWFORGE_ADO_PAT", "test-pat");
        try
        {
            using var provider = Build([.. ValidConfig()]);

            var first = provider.GetRequiredService<IPullRequestSource>();
            var second = provider.GetRequiredService<IPullRequestSource>();

            // Pins the ADO pooling contract: one VssConnection (and its cached typed
            // clients) per process — see the remark on AdoPullRequestSource.
            Assert.Same(first, second);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REVIEWFORGE_ADO_PAT", previousPat);
        }
    }

    [Fact]
    public void Ado_org_url_over_http_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Ado:OrgUrl", "http://dev.azure.com/x"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AdoOptions>>().Value);

        Assert.Contains("Ado:OrgUrl must be an https:// URL", ex.Message);
    }

    [Fact]
    public void Ado_org_url_non_url_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Ado:OrgUrl", "not-a-url"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AdoOptions>>().Value);

        Assert.Contains("not a valid fully-qualified http, https", ex.Message);
    }

    [Fact]
    public void Chat_provider_is_restricted_to_openai_providers()
    {
        using var provider = Build([.. With(ValidConfig(), ("Reasoning:Provider", "bogus"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);

        Assert.Contains("Provider", ex.Message);
    }

    [Fact]
    public void Worker_count_below_one_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Host:WorkerCount", "0"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<HostOptions>>().Value);

        Assert.Contains("WorkerCount must be between 1 and 64", ex.Message);
    }

    [Fact]
    public void Store_journal_mode_outside_wal_delete_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Persistence:JournalMode", "Truncate"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);

        Assert.Contains("JournalMode must be Wal | Delete", ex.Message);
    }

    [Theory]
    [InlineData("Persistence:JournalMode", "2")] // Enum.TryParse accepts undefined numerics —
    public void Undefined_numeric_enum_values_are_rejected_at_startup(string key, string value)
    {
        using var provider = Build([.. With(ValidConfig(), (key, value))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<PersistenceOptions>>().Value);

        Assert.Contains(key.Split(':')[1], ex.Message);
    }


    [Fact]
    public void Grouped_toml_models_bind_and_environment_overrides()
    {
        var path = Path.Combine(Path.GetTempPath(), $"reviewforge-models-{Guid.NewGuid():N}.toml");
        var prefix = $"RF_MODEL_TEST_{Guid.NewGuid():N}_";
        var modelKey = prefix + "Reasoning__Models__Full__Model";
        var effortKey = prefix + "Reasoning__Models__Fast__ReasoningEffort";
        File.WriteAllText(path, """
            [Reasoning.Models.Full]
            Model = 'toml-full'
            ReasoningEffort = 'High'
            [Reasoning.Models.Fast]
            ReasoningEffort = 'Low'
            """);
        Environment.SetEnvironmentVariable(modelKey, "env-full");
        Environment.SetEnvironmentVariable(effortKey, "None");
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    ValidConfig().ToDictionary(c => c.Item1, c => (string?)c.Item2))
                .AddTomlFile(path, optional: false).AddEnvironmentVariables(prefix).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(configuration);
            using var provider = services.BuildServiceProvider();
            var factory = provider.GetRequiredService<IChatClientFactory>();

            Assert.Equal("env-full", factory.CreateChatOptions(ChatTier.Full).ModelId);
            Assert.Equal("env-full", factory.CreateChatOptions(ChatTier.Fast).ModelId);
            Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.High,
                factory.CreateChatOptions(ChatTier.Full).Reasoning!.Effort);
            Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.None,
                factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
        }
        finally
        {
            Environment.SetEnvironmentVariable(modelKey, null);
            Environment.SetEnvironmentVariable(effortKey, null);
            File.Delete(path);
        }
    }

    [Fact]
    public void Legacy_flat_model_cannot_satisfy_required_full_model()
    {
        using var provider = Build([.. ValidConfig().Where(c => c.Item1 != "Reasoning:Models:Full:Model"),
            ("Reasoning:Model", "legacy")]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
    }

    [Theory]
    [InlineData("High")]
    [InlineData("bogus")]
    public void Legacy_review_effort_does_not_default_canonical_tiers(string legacyEffort)
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:Model", "full"), ("Review:ReasoningEffort", legacyEffort))]);
        var factory = provider.GetRequiredService<IChatClientFactory>();

        Assert.Null(factory.CreateChatOptions(ChatTier.Full).Reasoning!.Effort);
        Assert.Null(factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Fact]
    public void Legacy_model_keys_in_a_later_provider_do_not_override_canonical_models()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                With(ValidConfig(), ("Reasoning:Models:Full:Model", "full"), ("Reasoning:Models:Fast:Model", "fast"))
                    .ToDictionary(c => c.Item1, c => (string?)c.Item2))
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Reasoning:Model"] = "legacy-full",
                ["Reasoning:FollowUpModel"] = "legacy-fast",
                ["Reasoning:LegacyReasoningEffort"] = "High",
            }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration);
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IChatClientFactory>();

        Assert.Equal("full", factory.CreateChatOptions(ChatTier.Full).ModelId);
        Assert.Equal("fast", factory.CreateChatOptions(ChatTier.Fast).ModelId);
        Assert.Null(factory.CreateChatOptions(ChatTier.Full).Reasoning!.Effort);
        Assert.Null(factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Fact]
    public void Grouped_models_bind_hierarchical_keys()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:Model", "openai:full"),
            ("Reasoning:Models:Fast:Model", "openai:fast"),
            ("Reasoning:Models:Full:ReasoningEffort", "Low"))]);
        var options = provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value;
        var factory = provider.GetRequiredService<IChatClientFactory>();

        Assert.Equal("openai:full", options.Models.Full.Model);
        Assert.Equal("openai:fast", options.Models.Fast.Model);
        Assert.Equal("full", factory.CreateChatOptions(ChatTier.Full).ModelId);
        Assert.Equal("fast", factory.CreateChatOptions(ChatTier.Fast).ModelId);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.Low,
            factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Fact]
    public void Grouped_effort_overrides_legacy_review_effort()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:ReasoningEffort", "High"),
            ("Reasoning:Models:Fast:ReasoningEffort", "None"),
            ("Review:ReasoningEffort", "Low"))]);
        var factory = provider.GetRequiredService<IChatClientFactory>();

        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.High,
            factory.CreateChatOptions(ChatTier.Full).Reasoning!.Effort);
        Assert.Equal(Microsoft.Extensions.AI.ReasoningEffort.None,
            factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Theory]
    [InlineData("Full", "bogus")]
    [InlineData("Fast", "999")]
    [InlineData("Full", "999")]
    [InlineData("Fast", "bogus")]
    [InlineData("Full", "")]
    [InlineData("Fast", " ")]
    public void Invalid_grouped_effort_fails_binding_or_validation(string tier, string effort)
    {
        using var provider = Build([.. With(ValidConfig(),
            ($"Reasoning:Models:{tier}:ReasoningEffort", effort))]);

        var exception = Record.Exception(() => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);

        Assert.NotNull(exception);
        Assert.True(exception is OptionsValidationException or InvalidOperationException);
        Assert.Contains("ReasoningEffort", exception.Message);
    }

    [Fact]
    public void Grouped_models_bind_when_configuration_is_a_section_without_provider_metadata()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            With(ValidConfig(), ("Reasoning:Models:Full:Model", "canonical"))
                .ToDictionary(c => $"Scope:{c.Item1}", c => (string?)c.Item2)).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration.GetSection("Scope"));
        using var provider = services.BuildServiceProvider();

        Assert.Equal("canonical", provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value.Models.Full.Model);
    }

    [Fact]
    public void Grouped_full_model_satisfies_required_validation()
    {
        using var provider = Build([.. With(ValidConfig(), ("Reasoning:Models:Full:Model", "full"))]);
        var factory = provider.GetRequiredService<IChatClientFactory>();

        Assert.Equal("full", factory.CreateChatOptions(ChatTier.Full).ModelId);
        Assert.Equal("full", factory.CreateChatOptions(ChatTier.Fast).ModelId);
        Assert.Null(factory.CreateChatOptions(ChatTier.Full).Reasoning!.Effort);
        Assert.Null(factory.CreateChatOptions(ChatTier.Fast).Reasoning!.Effort);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Blank_grouped_full_model_is_rejected(string model)
    {
        using var provider = Build([.. With(ValidConfig(), ("Reasoning:Models:Full:Model", model))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
    }

    [Fact]
    public void Grouped_configuration_requires_a_full_model()
    {
        using var provider = Build([.. ValidConfig().Where(c => c.Item1 != "Reasoning:Models:Full:Model"),
            ("Reasoning:Models:Fast:Model", "fast")]);

        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);

        Assert.Contains("Model", exception.Message);
    }

    [Fact]
    public void Grouped_prefix_mismatch_fails_options_validation()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:Model", "openai:full"),
            ("Reasoning:Models:Fast:Model", "openai-codex:fast"))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
    }

    [Fact]
    public void Followup_model_with_mismatched_provider_prefix_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:Model", "openai-codex:gpt-5.6-luna"),
            ("Reasoning:Models:Fast:Model", "openai:gpt-5-mini"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);

        Assert.Contains("Models:Fast:Model", ex.Message);
    }

    [Fact]
    public void Followup_model_with_matching_prefix_validates()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Reasoning:Models:Full:Model", "openai-codex:gpt-5.6-luna"),
            ("Reasoning:Models:Fast:Model", "openai-codex:gpt-5.6-luna-mini"))]);

        Assert.Equal("openai-codex:gpt-5.6-luna-mini",
            provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value.Models.Fast.Model);
    }

    [Fact]
    public void Absent_followup_model_validates()
    {
        using var provider = Build(ValidConfig());

        var options = provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value;
        Assert.Null(options.Models.Fast.Model);
    }

    [Fact]
    public void Governor_acquire_timeout_below_one_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Reasoning:GovernorAcquireTimeoutSeconds", "0"))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
    }

    [Fact]
    public void Governor_max_concurrent_requests_below_one_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Reasoning:MaxConcurrentRequests", "0"))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value);
    }

    [Fact]
    public void Governor_resolves_default_cap_from_worker_count()
    {
        using var provider = Build([.. With(ValidConfig(), ("Host:WorkerCount", "3"))]);

        var options = provider.GetRequiredService<IOptions<ChatProviderOptions>>().Value;
        Assert.Equal(6, options.MaxConcurrentRequests);
        var governor = provider.GetRequiredService<LlmGovernor>();

        Assert.Equal(options.MaxConcurrentRequests, governor.MaxConcurrency);
    }

    [Fact]
    public void Git_section_binds_concurrency_and_targeted_fetch()
    {
        using var provider = Build([.. With(
            ValidConfig(),
            ("Git:MaxConcurrency", "3"),
            ("Git:TargetedFetchEnabled", "true"))]);

        var options = provider.GetRequiredService<IOptions<GitOptions>>().Value;
        Assert.Equal(3, options.MaxConcurrency);
        Assert.True(options.TargetedFetchEnabled);
    }

    [Fact]
    public void Store_journal_mode_accepts_case_insensitive_delete()
    {
        using var provider = Build([.. With(ValidConfig(), ("Persistence:JournalMode", "DELETE"))]);

        Assert.Equal("DELETE", provider.GetRequiredService<IOptions<PersistenceOptions>>().Value.JournalMode);
    }

    [Fact]
    public void Discovery_max_enqueues_below_one_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Discovery:MaxEnqueuesPerSweep", "0"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value);

        Assert.Contains("MaxEnqueuesPerSweep must be at least 1", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("17")]
    public void Discovery_parallelism_outside_1_to_16_is_rejected(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("Discovery:MaxDegreeOfParallelism", value))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value);

        Assert.Contains("MaxDegreeOfParallelism must be between 1 and 16", ex.Message);
    }

    [Fact]
    public void Discovery_warmup_max_per_sweep_below_one_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Discovery:WarmupMaxPerSweep", "0"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value);

        Assert.Contains("WarmupMaxPerSweep must be at least 1", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("9")]
    public void Discovery_warmup_concurrency_outside_1_to_8_is_rejected(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("Discovery:WarmupConcurrency", value))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DiscoveryOptions>>().Value);

        Assert.Contains("WarmupConcurrency must be between 1 and 8", ex.Message);
    }

    [Fact]
    public void Invalid_clean_run_vote_is_rejected_at_options_validation()
    {
        using var provider = Build([.. With(ValidConfig(), ("Review:CleanRunVote", "Bogus"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ReviewOptions>>().Value);

        Assert.Contains("CleanRunVote", ex.Message);
    }

    [Theory]
    [InlineData("None")]
    [InlineData("NoResponse")]
    [InlineData("Approved")]
    [InlineData("ApprovedWithSuggestions")]
    [InlineData("approved")]
    public void Valid_clean_run_votes_pass_options_validation(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("Review:CleanRunVote", value))]);

        Assert.Equal(value, provider.GetRequiredService<IOptions<ReviewOptions>>().Value.CleanRunVote);
    }

    [Fact]
    public void Api_keys_in_serialized_configuration_are_ignored()
    {
        var previous = Environment.GetEnvironmentVariable(ApiKeyOptions.KeysEnvironmentVariable);
        Environment.SetEnvironmentVariable(ApiKeyOptions.KeysEnvironmentVariable, null);
        try
        {
            using var provider = Build(
                [.. ValidConfig(), ("Api:Keys:0", "config-secret")]);

            var ex = Assert.Throws<OptionsValidationException>(
                () => provider.GetRequiredService<IOptions<ApiKeyOptions>>().Value);
            Assert.Contains(ApiKeyOptions.KeysEnvironmentVariable, ex.Message);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ApiKeyOptions.KeysEnvironmentVariable, previous);
        }
    }

    [Fact]
    public void AutoFix_defaults_resolve()
    {
        using var provider = Build([.. ValidConfig()]);

        var options = provider.GetRequiredService<IOptions<AutoFixOptions>>().Value;
        Assert.False(options.Enabled);
        Assert.Empty(options.AllowedAuthors);
        Assert.Equal(3, options.MaxFixesPerRun);
    }

    [Fact]
    public void AutoFix_enabled_without_allowed_authors_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("AutoFix:Enabled", "true"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AutoFixOptions>>().Value);

        Assert.Contains("AllowedAuthors must be non-empty", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("51")]
    public void AutoFix_max_fixes_out_of_range_is_rejected(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("AutoFix:MaxFixesPerRun", value))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<AutoFixOptions>>().Value);
    }

    [Fact]
    public void Resolve_enabled_requires_identity_in_resolve_section()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Resolve:Enabled", "true"),
            ("Resolve:AllowedAuthors:0", "creator-1"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ResolveOptions>>().Value);

        Assert.Contains("Resolve:CommitAuthorName and Resolve:CommitAuthorEmail", ex.Message);
    }

    [Fact]
    public void Resolve_disabled_does_not_require_commit_identity()
    {
        using var provider = Build([.. ValidConfig()]);

        var options = provider.GetRequiredService<IOptions<ResolveOptions>>().Value;

        Assert.False(options.Enabled);
        Assert.Null(options.CommitAuthorName);
        Assert.Null(options.CommitAuthorEmail);
    }

    [Fact]
    public void Push_credentials_bind_identity_from_resolve_options()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Resolve:CommitAuthorName", "resolve-bot"),
            ("Resolve:CommitAuthorEmail", "resolve@example.test"),
            ("AutoFix:CommitAuthorName", "stale-review-bot"),
            ("AutoFix:CommitAuthorEmail", "stale-review@example.test"))]);

        var credentials = provider.GetRequiredService<PushCredentials>();

        Assert.Equal("resolve-bot", credentials.AuthorName);
        Assert.Equal("resolve@example.test", credentials.AuthorEmail);
    }

    [Fact]
    public void Resolve_identity_binds_from_resolve_section()
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Resolve:Enabled", "true"),
            ("Resolve:AllowedAuthors:0", "creator-1"),
            ("Resolve:CommitAuthorName", "reviewforge[bot]"),
            ("Resolve:CommitAuthorEmail", "reviewforge@example.com"))]);

        var options = provider.GetRequiredService<IOptions<ResolveOptions>>().Value;

        Assert.Equal("reviewforge[bot]", options.CommitAuthorName);
        Assert.Equal("reviewforge@example.com", options.CommitAuthorEmail);
    }

    [Fact]
    public void Resolve_enabled_without_allowed_authors_is_rejected()
    {
        using var provider = Build([.. With(ValidConfig(), ("Resolve:Enabled", "true"))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ResolveOptions>>().Value);

        Assert.Contains("Resolve:AllowedAuthors must be non-empty", ex.Message);
    }

    [Theory]
    [InlineData("Bogus")]
    [InlineData("2")]
    public void Resolve_commit_granularity_must_be_per_thread_or_single(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("Resolve:CommitGranularity", value))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ResolveOptions>>().Value);

        Assert.Contains("Resolve:CommitGranularity", ex.Message);
    }

    [Theory]
    [InlineData("echo", "ok;bad")]
    [InlineData("echo", "$(bad)")]
    public void Resolve_verify_command_rejects_shell_metacharacters(string executable, string argument)
    {
        using var provider = Build([.. With(ValidConfig(),
            ("Resolve:VerifyCommand:0", executable), ("Resolve:VerifyCommand:1", argument))]);

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ResolveOptions>>().Value);

        Assert.Contains("Resolve:VerifyCommand", ex.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("51")]
    public void Resolve_max_threads_out_of_range_is_rejected(string value)
    {
        using var provider = Build([.. With(ValidConfig(), ("Resolve:MaxThreadsPerRun", value))]);

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<ResolveOptions>>().Value);
    }

}

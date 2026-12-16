using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.AutoFix.Fixers;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Ado;

namespace ReviewForge.Service;

public static partial class ServiceCollectionExtensions
{
    private static IServiceCollection AddReviewForgePipeline(this IServiceCollection services, IConfiguration configuration)
    {
        if (configuration.GetValue<bool>(
                $"{ReviewOptions.SectionName}:Enrichment:{nameof(ReviewEnrichmentOptions.SymbolUsageEnabled)}"))
            services.AddSingleton<IContextEnricher, SymbolUsageEnricher>();

        services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier"));
        services.AddSingleton<IFindingFixer>(_ => new HomoglyphIdentifierFixer("homoglyph/confusable-keyword"));
        services.AddSingleton<IFindingFixer[]>(sp => sp.GetServices<IFindingFixer>().ToArray());

        services.AddSingleton(sp => sp.GetRequiredService<IOptions<DiscoveryOptions>>().Value);
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<PersistenceOptions>>().Value.Retention);
        services.AddSingleton<DiscoveryCandidateEvaluator>();
        services.AddSingleton<DiscoveryRunScheduler>();
        services.AddSingleton<DiscoveryWarmup>();
        services.AddSingleton<DiscoveryService>();
        services.AddSingleton<ResolvePushRecoveryService>();
        var discovery = configuration.GetSection(DiscoveryOptions.SectionName).Get<DiscoveryOptions>() ?? new DiscoveryOptions();
        if (discovery.SweepInterval is not null && discovery.Creators.Length == 0 && !discovery.AllowAllCreators)
            throw new InvalidOperationException(
                "Discovery:Creators must be a non-empty allowlist when Discovery:SweepInterval is enabled " +
                "(or set Discovery:AllowAllCreators=true to accept PRs from any author explicitly).");

        services.AddSingleton(typeof(PushCredentials), sp =>
        {
            var ado = sp.GetRequiredService<IOptions<AdoOptions>>().Value;
            var resolve = sp.GetRequiredService<ResolveOptions>();
            return new PushCredentials(ado.Pat, resolve.CommitAuthorName, resolve.CommitAuthorEmail);
        });
        services.AddSingleton<AgentFactory>();
        services.AddSingleton<StageCatalog>(sp => new StageCatalog(
            sp.GetRequiredService<IPullRequestSource>(),
            sp.GetRequiredService<IFindingStore>(),
            sp.GetRequiredService<RepoCheckoutPool>(),
            sp.GetService<IContextEnricher>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetRequiredService<IOptions<ReviewOptions>>(),
            sp.GetRequiredService<IOptions<ResolveOptions>>(),
            sp.GetRequiredService<IOptions<WorkspaceOptions>>(),
            sp.GetRequiredService<IOptions<AutoFixOptions>>(),
            sp.GetRequiredService<IOptions<VerifyFindingsOptions>>(),
            sp.GetServices<IFindingFixer>(),
            sp.GetRequiredService<IGitOps>(),
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<PushCredentials>(),
            sp.GetRequiredService<IChatClientFactory>()));
        services.AddSingleton<ResolveContextInitializer>();
        services.AddSingleton<IPipelineBuilder, ReviewPipelineBuilder>();

        // Schema preparation must finish before any consumer starts.
        services.Configure<Microsoft.Extensions.Hosting.HostOptions>(options => options.ServicesStartConcurrently = false);
        if (configuration.GetValue<bool>($"{AgentTraceOptions.SectionName}:Enabled"))
            services.AddHostedService<AgentTraceStartupTask>();
        services.AddHostedService<WorkspaceStartupTask>();
        services.AddHostedService<PersistenceStartupTask>();
        services.AddHostedService<ReviewWorker>();
        services.AddHostedService<DiscoverySweepWorker>();
        services.AddHostedService<CheckoutEvictionWorker>();
        services.AddHostedService<TelemetryGaugeRegistration>();
        services.AddHostedService<ShellReaperService>();
        services.AddHostedService<ModelProfileCleanupService>();
        return services;
    }
}
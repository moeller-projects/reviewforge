using Microsoft.Extensions.Options;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Ado;
using ReviewForge.Infrastructure.Search;
using ReviewForge.Service.OrgContext;

namespace ReviewForge.Service;

public static partial class ServiceCollectionExtensions
{
    private static IServiceCollection AddReviewForgeOrgContext(this IServiceCollection services, IConfiguration configuration)
    {
        AddValidatedOptions<OrgContextOptions>(services, configuration, OrgContextOptions.SectionName);
        if (!configuration.GetValue<bool>($"{OrgContextOptions.SectionName}:Enabled")) return services;

        services.AddSingleton<IRepositoryCatalog>(sp => new AdoRepositoryCatalog(
            sp.GetRequiredService<IOptions<AdoOptions>>().Value,
            sp.GetRequiredService<ILogger<AdoRepositoryCatalog>>()));
        services.AddSingleton(sp => new OrgManifestStore(sp.GetRequiredService<IWorkspaceFs>(),
            sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir));
        services.AddSingleton(sp => new OrgSyncService(
            sp.GetRequiredService<IRepositoryCatalog>(), sp.GetRequiredService<IGitOps>(),
            sp.GetRequiredService<IWorkspaceFs>(), sp.GetRequiredService<OrgManifestStore>(),
            sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir,
            sp.GetRequiredService<IOptions<AdoOptions>>().Value.Pat,
            sp.GetRequiredService<IOptions<OrgContextOptions>>().Value,
            sp.GetRequiredService<ILogger<OrgSyncService>>()));
        services.AddSingleton<IOrgCodeSearch>(sp => new RipgrepOrgCodeSearch(
            sp.GetRequiredService<IProcessRunner>(),
            sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir,
            sp.GetRequiredService<IOptions<OrgContextOptions>>().Value));
        services.AddSingleton(sp => new OrgContextToolFactory(
            sp.GetRequiredService<OrgManifestStore>(), sp.GetRequiredService<IOrgCodeSearch>(),
            sp.GetRequiredService<IGitOps>(), sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir,
            sp.GetRequiredService<IOptions<OrgContextOptions>>().Value,
            ReviewForge.Core.Reasoning.RepoReadTools.DefaultMaxLines));
        services.AddHostedService<OrgContextStartupTask>();
        services.AddHostedService<OrgContextSyncWorker>();
        services.AddHealthChecks().AddCheck<OrgContextHealthCheck>("org-context");
        return services;
    }
}

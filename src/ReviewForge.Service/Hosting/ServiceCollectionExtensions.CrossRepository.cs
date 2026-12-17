using Microsoft.Extensions.Options;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Ado;

namespace ReviewForge.Service;

public static partial class ServiceCollectionExtensions
{
    private static void AddCrossRepositoryAccess(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CrossRepositoryOptions>()
            .Bind(configuration.GetSection(CrossRepositoryOptions.SectionName))
            .ValidateOnStart();
        if (!configuration.GetValue<bool>($"{CrossRepositoryOptions.SectionName}:Enabled")) return;

        services.AddSingleton<IOrganizationRepositorySource>(sp => sp.GetRequiredService<AdoPullRequestSource>());
        services.AddSingleton(sp => new ExternalRepositoryCache(
            sp.GetRequiredService<IOrganizationRepositorySource>(), sp.GetRequiredService<IGitOps>(),
            sp.GetRequiredService<IWorkspaceFs>(),
            Path.Combine(sp.GetRequiredService<IOptions<WorkspaceOptions>>().Value.WorkDir, "external-repositories"),
            sp.GetRequiredService<IOptions<AdoOptions>>().Value.Pat, sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<ExternalRepositoryCache>>()));
        services.AddSingleton<IExternalRepositoryCache>(sp => sp.GetRequiredService<ExternalRepositoryCache>());
        services.AddHostedService<ExternalRepositorySyncWorker>();
    }
}

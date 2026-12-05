using Microsoft.EntityFrameworkCore.Design;
using ReviewForge.Infrastructure.Persistence;

namespace ReviewForge.Service;

/// <summary>Reads service configuration for EF tooling without starting the host or requiring provider credentials.</summary>
public sealed class FindingStoreDesignTimeFactory : IDesignTimeDbContextFactory<FindingStoreDbContext>
{
    public FindingStoreDbContext CreateDbContext(string[] args)
    {
        using var arguments = new ConfigurationManager();
        arguments.AddCommandLine(args);
        var root = arguments[HostDefaults.ContentRootKey];
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            throw new ArgumentException("EF tooling requires -- --contentRoot <absolute-service-directory> to select application configuration.", nameof(args));
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args, ContentRootPath = root, ApplicationName = typeof(Program).Assembly.GetName().Name,
        });
        using var configuration = builder.Configuration;
        ServiceConfiguration.Apply(configuration, builder.Environment, args);
        var options = configuration.GetSection(PersistenceOptions.SectionName).Get<PersistenceOptions>() ?? new();
        var journal = ServiceCollectionExtensions.ParseDefinedEnum<StoreJournalMode>(options.JournalMode, "Persistence:JournalMode");
        return SqliteDatabaseInitializer.CreateContext(options.StoreConnectionString, journal);
    }
}

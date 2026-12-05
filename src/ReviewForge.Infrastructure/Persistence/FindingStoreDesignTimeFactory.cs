using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>Creates a context for EF tooling without starting the service or reading credentials.</summary>
public sealed class FindingStoreDesignTimeFactory : IDesignTimeDbContextFactory<FindingStoreDbContext>
{
    public FindingStoreDbContext CreateDbContext(string[] args)
        => new(new DbContextOptionsBuilder<FindingStoreDbContext>()
            .UseSqlite("Data Source=reviewforge.db").Options);
}

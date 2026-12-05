using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>Applies pending EF migrations explicitly before persistence adapters are used.</summary>
public sealed class SqliteDatabaseInitializer(
    string connectionString,
    StoreJournalMode journalMode = StoreJournalMode.Wal) : IPersistenceInitializer
{
    public async Task InitializeAsync(CancellationToken ct)
    {
        await using var db = CreateContext(connectionString, journalMode);
        await db.Database.MigrateAsync(ct).ConfigureAwait(false);
    }

    public static FindingStoreDbContext CreateContext(
        string connectionString, StoreJournalMode journalMode = StoreJournalMode.Wal)
        => new(CreateOptions(connectionString, journalMode));

    internal static DbContextOptions<FindingStoreDbContext> CreateOptions(
        string connectionString, StoreJournalMode journalMode)
        => new DbContextOptionsBuilder<FindingStoreDbContext>()
            .UseSqlite(connectionString)
            .AddInterceptors(new SqliteConnectionPragmasInterceptor(journalMode: journalMode))
            .Options;
}

using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Reflection;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence.Migrations;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SqliteMigrationsTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), "rf-migrations-" + Guid.NewGuid().ToString("N") + ".db");
    private string ConnectionString => $"Data Source={_Path};Pooling=False";
    private FindingStoreDbContext Context() => new(new DbContextOptionsBuilder<FindingStoreDbContext>().UseSqlite(ConnectionString).Options);

    [Fact]
    public async Task Store_applies_all_migrations_and_reopen_preserves_history()
    {
        _ = new SqliteFindingStore(ConnectionString);
        await using var db = Context();
        var applied = (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken)).ToArray();
        Assert.NotEmpty(applied);
        Assert.Equal(db.Database.GetMigrations(), applied);

        _ = new SqliteFindingStore(ConnectionString);
        Assert.Equal(applied, await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Queue_first_initializes_the_same_history_and_keeps_enqueued_work()
    {
        var queue = new SqliteReviewQueue(ConnectionString);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        Assert.True(queue.TryEnqueue(request).Accepted);
        _ = new SqliteFindingStore(ConnectionString);
        Assert.Equal(request.RunId, new SqliteReviewQueue(ConnectionString).TryGetQueued(request.RunId)!.RunId);
        await using var db = Context();
        Assert.Single(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Unversioned_current_database_is_adopted_without_changing_rows_or_audit_flags()
    {
        var store = new SqliteFindingStore(ConnectionString);
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.Full,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new StoredFinding("key", "rule", "high", "title", "f.cs", 3, 42, "fix-json", "finding-json", true, true)]);
        await store.SaveRunAsync(run, TestContext.Current.CancellationToken);
        await store.FinalizeExecutionAsync(run.Id, DateTimeOffset.UtcNow, TestContext.Current.CancellationToken);
        Execute("DROP TABLE __EFMigrationsHistory");

        var reopened = new SqliteFindingStore(ConnectionString);

        Assert.Equal(run.Findings, (await reopened.GetRunAsync(run.Id, TestContext.Current.CancellationToken))!.Findings);
        Assert.True(await reopened.IsExecutionFinalizedAsync(run.Id, TestContext.Current.CancellationToken));
        await using var db = Context();
        Assert.Single(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("CREATE TABLE OtherApp (Id INTEGER)")]
    [InlineData("CREATE TABLE Runs (Id TEXT PRIMARY KEY)")]
    [InlineData("ALTER TABLE Runs ADD COLUMN Unexpected TEXT")]
    [InlineData("ALTER TABLE Runs RENAME COLUMN Org TO WrongOrg")]
    [InlineData("ALTER TABLE Runs DROP COLUMN Success")]
    public async Task Unrecognized_unversioned_schemas_are_not_stamped(string mutation)
    {
        if (mutation.StartsWith("ALTER", StringComparison.Ordinal)) Execute(InitialSqliteSchema.CreateSql);
        Execute(mutation);

        Assert.Throws<InvalidOperationException>(() => new SqliteFindingStore(ConnectionString));

        await using var db = Context();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("DROP INDEX IX_FindingDecisions_RunId_FindingId_Version; CREATE INDEX IX_FindingDecisions_RunId_FindingId_Version ON FindingDecisions(RunId,FindingId,Version)")]
    [InlineData("DROP INDEX IX_ResolveActions_Pr_Thread; CREATE UNIQUE INDEX IX_ResolveActions_Pr_Thread ON ResolveActions(Org,Project,RepositoryId,PrId,ThreadId) WHERE PrId>0")]
    [InlineData("CREATE UNIQUE INDEX UnexpectedUniqueHead ON Runs(HeadSha)")]
    public void Conflicting_legacy_uniqueness_index_is_not_silently_adopted(string mutation)
    {
        Execute(InitialSqliteSchema.CreateSql);
        Execute(mutation);

        Assert.Throws<InvalidOperationException>(() => new SqliteFindingStore(ConnectionString));
    }

    [Fact]
    public void Unknown_migration_history_is_rejected_without_downgrading()
    {
        _ = new SqliteFindingStore(ConnectionString);
        Execute("INSERT INTO __EFMigrationsHistory VALUES ('29990101000000_Unknown', '99.0.0')");
        Assert.Throws<InvalidOperationException>(() => new SqliteFindingStore(ConnectionString));
    }

    [Fact]
    public async Task Failed_legacy_backfill_rolls_back_and_can_be_retried_without_losing_rows()
    {
        Execute(InitialSqliteSchema.CreateSql);
        Execute("""
            DROP INDEX IX_Runs_HistoryTicks;
            DROP INDEX IX_Runs_PrHistoryTicks;
            ALTER TABLE Runs DROP COLUMN StartedAtUtcTicks;
            INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,StartedAt,Success)
                VALUES ('AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE','o','p','r',1,'head','Full','Review','invalid-date',1);
            """);
        Assert.Throws<FormatException>(() => new SqliteFindingStore(ConnectionString));
        await using var db = Context();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Execute("UPDATE Runs SET StartedAt='2026-09-17 10:00:00.1234567+02:00'");
        var store = new SqliteFindingStore(ConnectionString);
        var run = await store.GetRunAsync(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"), TestContext.Current.CancellationToken);
        Assert.Equal("head", run!.HeadSha);
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT StartedAtUtcTicks FROM Runs";
        Assert.Equal(new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1234567).UtcTicks,
            (long)command.ExecuteScalar()!);
    }

    [Fact]
    public async Task A_genuine_pending_migration_is_applied_and_failure_does_not_mark_it_complete()
    {
        _ = new SqliteFindingStore(ConnectionString);
        await using var db = new FindingStoreDbContext(new DbContextOptionsBuilder<FindingStoreDbContext>()
            .UseSqlite(ConnectionString).ReplaceService<IMigrationsAssembly, FutureMigrationsAssembly>().Options);
        Execute("CREATE TABLE MigrationProbe (Value TEXT); INSERT INTO MigrationProbe VALUES ('preserve')");
        Assert.Throws<SqliteException>(() => SqliteSchemaInitializer.Initialize(db, TestContext.Current.CancellationToken));
        Assert.Single(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Execute("DROP TABLE MigrationProbe");

        SqliteSchemaInitializer.Initialize(db, TestContext.Current.CancellationToken);
        SqliteSchemaInitializer.Initialize(db, TestContext.Current.CancellationToken);

        Assert.Equal(2, (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken)).Count());
        // A downgraded binary must now refuse the newer history.
        Assert.Throws<InvalidOperationException>(() => new SqliteFindingStore(ConnectionString));
    }

    [Fact]
    public async Task Cancellation_during_legacy_backfill_rolls_back_before_history_is_recorded()
    {
        Execute(InitialSqliteSchema.CreateSql);
        Execute("""
            DROP INDEX IX_Runs_HistoryTicks;
            DROP INDEX IX_Runs_PrHistoryTicks;
            ALTER TABLE Runs DROP COLUMN StartedAtUtcTicks;
            INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,StartedAt,Success)
                VALUES ('AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE','o','p','r',1,'head','Full','Review','2026-09-17 10:00:00+02:00',1);
            CREATE TRIGGER CancelBackfill AFTER UPDATE OF StartedAtUtcTicks ON Runs BEGIN SELECT cancel_upgrade(); END;
            """);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        await using var connection = new SqliteConnection(ConnectionString);
        connection.CreateFunction("cancel_upgrade", () => { cancellation.Cancel(); return 0; });
        await using var db = new FindingStoreDbContext(new DbContextOptionsBuilder<FindingStoreDbContext>().UseSqlite(connection).Options);

        Assert.ThrowsAny<OperationCanceledException>(() => SqliteSchemaInitializer.Initialize(db, cancellation.Token));

        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name='StartedAtUtcTicks'";
        Assert.Equal(0L, check.ExecuteScalar());
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        Execute("DROP TRIGGER CancelBackfill");
        _ = new SqliteFindingStore(ConnectionString);
    }

    [Fact]
    public async Task Abandoned_migration_lock_obeys_cancellation_and_is_not_silently_removed()
    {
        _ = new SqliteFindingStore(ConnectionString);
        Execute("INSERT OR REPLACE INTO __EFMigrationsLock (Id,Timestamp) VALUES (1,'2026-01-01')");
        await using var db = Context();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        Assert.ThrowsAny<OperationCanceledException>(() => SqliteSchemaInitializer.Initialize(db, cancellation.Token));
        // Explicit operator repair is required; application never steals a potentially live lock.
        Execute("DELETE FROM __EFMigrationsLock");
        SqliteSchemaInitializer.Initialize(db, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Design_time_factory_and_initial_down_migration_work_on_disposable_databases()
    {
        await using var design = new FindingStoreDesignTimeFactory().CreateDbContext([]);
        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", design.Database.ProviderName);
        _ = new SqliteFindingStore(ConnectionString);
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync("0", TestContext.Current.CancellationToken);
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        _ = new SqliteReviewQueue(ConnectionString);
        Assert.Single(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    private void Execute(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Single-use EF discovery double: exercises a pending migration without shipping test DDL.
    public sealed class FutureMigrationsAssembly : IMigrationsAssembly
    {
        public IReadOnlyDictionary<string, TypeInfo> Migrations { get; } = new Dictionary<string, TypeInfo>
        {
            ["20261205202635_InitialSqliteSchema"] = typeof(InitialSqliteSchema).GetTypeInfo(),
            ["20261205202636_Probe"] = typeof(ProbeMigration).GetTypeInfo(),
        };
        public ModelSnapshot ModelSnapshot { get; } = new FutureSnapshot();
        public Assembly Assembly => typeof(ProbeMigration).Assembly;
        public void AddMigrations(Assembly assembly) => throw new NotSupportedException("Fixed test migration set.");
        public string? FindMigrationId(string nameOrId) => Migrations.Keys.FirstOrDefault(id => id == nameOrId);
        public Migration CreateMigration(TypeInfo migrationClass, string activeProvider)
        {
            var migration = (Migration)Activator.CreateInstance(migrationClass.AsType())!;
            migration.ActiveProvider = activeProvider;
            return migration;
        }
    }

    private sealed class FutureSnapshot : FindingStoreDbContextModelSnapshot
    {
        public override string LastMigrationId => "20261205202636_Probe";
    }

    [Migration("20261205202636_Probe")]
    public sealed class ProbeMigration : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("CREATE TABLE MigrationProbe (Value TEXT)");
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_Path + suffix)) File.Delete(_Path + suffix);
    }
}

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
    private FindingStoreDbContext Context() => SqliteDatabaseInitializer.CreateContext(ConnectionString);
    private Task InitializeAsync(CancellationToken ct) => new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);

    [Fact]
    public void Constructors_do_not_create_a_database()
    {
        _ = new SqliteFindingStore(ConnectionString);
        _ = new SqliteReviewQueue(ConnectionString);
        using var db = Context();
        Assert.False(File.Exists(_Path));
    }

    [Fact]
    public async Task Initializer_drops_legacy_pushed_fixes_but_keeps_resolve_and_execution_tables()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeAsync(ct);
        await using var db = Context();
        Assert.False(await TableExistsAsync(db, "PushedFixes", ct));
        Assert.True(await TableExistsAsync(db, "ResolveActions", ct));
        Assert.True(await TableExistsAsync(db, "ResolvePushIntents", ct));
        Assert.True(await TableExistsAsync(db, "RunExecutions", ct));

        await InitializeAsync(ct);
        Assert.False(await TableExistsAsync(db, "PushedFixes", ct));
        Assert.True(await TableExistsAsync(db, "ResolvePushIntents", ct));
    }

    [Fact]
    public async Task Initializer_applies_all_migrations_and_repeat_preserves_history_and_queue()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeAsync(ct);
        await using var db = Context();
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        Assert.NotEmpty(applied);
        Assert.Equal(db.Database.GetMigrations(), applied);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        Assert.True(new SqliteReviewQueue(ConnectionString).TryEnqueue(request).Accepted);

        await InitializeAsync(ct);

        Assert.Equal(applied, await db.Database.GetAppliedMigrationsAsync(ct));
        Assert.Equal(request.RunId, new SqliteReviewQueue(ConnectionString).TryGetQueued(request.RunId)!.RunId);
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Existing_owned_unversioned_schema_fails_without_stamping_history(bool completeSchema)
    {
        Execute(completeSchema ? InitialSqliteSchema.CreateSql : "CREATE TABLE Runs (Id TEXT PRIMARY KEY)");
        await Assert.ThrowsAsync<SqliteException>(() => InitializeAsync(TestContext.Current.CancellationToken));
        await using var db = Context();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_genuine_pending_migration_is_applied_and_failure_does_not_mark_it_complete()
    {
        var ct = TestContext.Current.CancellationToken;
        await InitializeAsync(ct);
        await using var db = new FindingStoreDbContext(new DbContextOptionsBuilder<FindingStoreDbContext>()
            .UseSqlite(ConnectionString).ReplaceService<IMigrationsAssembly, FutureMigrationsAssembly>().Options);
        Execute("CREATE TABLE MigrationProbe (Value TEXT); INSERT INTO MigrationProbe VALUES ('preserve')");
        await Assert.ThrowsAsync<SqliteException>(() => db.Database.MigrateAsync(ct));
        Assert.Equal(3, (await db.Database.GetAppliedMigrationsAsync(ct)).Count());
        Execute("DROP TABLE MigrationProbe");

        await db.Database.MigrateAsync(ct);
        await db.Database.MigrateAsync(ct);

        Assert.Equal(4, (await db.Database.GetAppliedMigrationsAsync(ct)).Count());
    }

    [Fact]
    public async Task Drop_legacy_table_preserves_resolve_records_and_run_execution_markers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261210171416_ResolvePushIntents", ct);
        var runId = Guid.NewGuid().ToString("D");
        Execute($"""
            INSERT INTO PushedFixes (RunId, Org, Project, RepositoryId, PrId, DedupeKey, CommitSha, CommitSubject,
                ThreadId, Pushed, AiDrafted, ReplyPosted, CreatedAt)
            VALUES ('{runId}', 'o', 'p', 'r', 1, 'key', 'sha', 'subject', NULL, 0, 0, 0, '2026-01-01T00:00:00+00:00');
            INSERT INTO ResolveActions (RunId, Org, Project, RepositoryId, PrId, ThreadId, Verdict, Outcome,
                CommitSha, ReplyPosted, CreatedAt, ReplyText)
            VALUES ('{runId}', 'o', 'p', 'r', 1, 42, 'Actionable', 'Fixed', 'sha', 0, '2026-01-01T00:00:00+00:00', 'reply');
            INSERT INTO ResolvePushIntents (RunId, Org, Project, RepositoryId, PrId, PinnedHeadSha, BranchName,
                CommitShasJson, ActionsJson, SummaryText, CloseSummary, CreatedAt, ConfirmedAt,
                RepliedThreadIdsJson, ActionCount, ReplyCount, SummaryPosted)
            VALUES ('{runId}', 'o', 'p', 'r', 1, 'head', 'branch', '[]', '[]', 'summary', 0,
                '2026-01-01T00:00:00+00:00', NULL, '[]', 0, 0, 0);
            INSERT INTO RunExecutions (RunId, CompletedTicks) VALUES ('{runId}', 123);
            """);

        await migrator.MigrateAsync(null, ct);

        Assert.False(await TableExistsAsync(db, "PushedFixes", ct));
        Assert.Equal(1, await db.ResolveActions.CountAsync(ct));
        Assert.Equal(1, await db.ResolvePushIntents.CountAsync(ct));
        await db.Database.OpenConnectionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM RunExecutions WHERE RunId=$runId AND CompletedTicks=123";
        command.Parameters.Add(new SqliteParameter("$runId", runId));
        Assert.Equal(1L, await command.ExecuteScalarAsync(ct));
    }

    [Fact]
    public async Task Caller_cancellation_is_propagated_before_migration()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InitializeAsync(cancellation.Token));
        await using var db = Context();
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Abandoned_migration_lock_obeys_cancellation_and_is_not_silently_removed()
    {
        await InitializeAsync(TestContext.Current.CancellationToken);
        Execute("INSERT OR REPLACE INTO __EFMigrationsLock (Id,Timestamp) VALUES (1,'2026-01-01')");
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => InitializeAsync(cancellation.Token));
        using (var connection = new SqliteConnection(ConnectionString))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM __EFMigrationsLock";
            Assert.Equal(1L, command.ExecuteScalar());
        }
        // Explicit operator repair is required; application never steals a potentially live lock.
        Execute("DELETE FROM __EFMigrationsLock");
        await InitializeAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Initial_down_migration_and_reinitialization_work_on_disposable_databases()
    {
        await InitializeAsync(TestContext.Current.CancellationToken);
        await using var db = Context();
        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", db.Database.ProviderName);
        await db.GetService<IMigrator>().MigrateAsync("0", TestContext.Current.CancellationToken);
        Assert.Empty(await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken));
        await InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken)).Count());
    }

    private static async Task<bool> TableExistsAsync(FindingStoreDbContext db, string name, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$name";
        parameter.Value = name;
        command.Parameters.Add(parameter);
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct)) != 0;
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
            ["20261210171416_ResolvePushIntents"] = typeof(_20261210171416_ResolvePushIntents).GetTypeInfo(),
            ["20261210203428_DropPushedFixes"] = typeof(_20261210203428_DropPushedFixes).GetTypeInfo(),
            ["20261210203429_Probe"] = typeof(ProbeMigration).GetTypeInfo(),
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
        public override string LastMigrationId => "20261210203429_Probe";
    }

    [Migration("20261210203429_Probe")]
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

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
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('ModelProfiles','ModelCalls','ExecutionActivities','IX_ModelProfiles_Expiry')"));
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
        Assert.Equal(db.Database.GetMigrations().Count() - 1, (await db.Database.GetAppliedMigrationsAsync(ct)).Count());
        Execute("DROP TABLE MigrationProbe");

        await db.Database.MigrateAsync(ct);
        await db.Database.MigrateAsync(ct);

        Assert.Equal(db.Database.GetMigrations().Count(), (await db.Database.GetAppliedMigrationsAsync(ct)).Count());
    }

    [Fact]
    public async Task Resolve_reply_attempt_upgrade_defaults_existing_rows_without_losing_bodies()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = Context();
        await db.GetService<IMigrator>().MigrateAsync("20261205202637_AddFixContinuations", ct);
        Execute("""
            INSERT INTO ResolveActions (RunId, Org, Project, RepositoryId, PrId, ThreadId, Verdict, Outcome, CommitSha, ReplyPosted, CreatedAt, ReplyText)
            VALUES ('11111111-1111-1111-1111-111111111111', 'o', 'p', 'r', 1, 7, 'Actionable', 'PushFailed', 'local', 0, '2026-01-01', 'immutable body')
            """);
        await InitializeAsync(ct);
        Assert.Equal(0L, Scalar("SELECT ReplyAttempted FROM ResolveActions"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM ResolveActions WHERE ReplyText = 'immutable body'"));
        Assert.False(db.Database.HasPendingModelChanges());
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
        Assert.Equal(db.Database.GetMigrations().Count(), (await db.Database.GetAppliedMigrationsAsync(TestContext.Current.CancellationToken)).Count());
    }

    [Fact]
    public async Task Profiling_upgrade_preserves_finalized_markers_and_down_up_never_erases_them()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261205202635_InitialSqliteSchema", ct);
        var finalized = Guid.NewGuid();
        var expiredIncomplete = Guid.NewGuid();
        var missingTimestamp = Guid.NewGuid();
        var existing = Guid.NewGuid();
        var unfinished = Guid.NewGuid();
        Execute($"""
            INSERT INTO ModelProfiles
                (RunId,ProfileId,ObservedCalls,Truncated,Incomplete,Finalized,CompletedTicks,ExpiresTicks,Expired,SchemaVersion)
            VALUES
                ('{finalized:D}','p1',0,0,0,1,123,456,0,1),
                ('{expiredIncomplete:D}','p2',0,0,1,1,234,1,1,1),
                ('{missingTimestamp:D}','p3',0,0,1,1,NULL,NULL,0,1),
                ('{existing:D}','p4',0,0,0,1,999,NULL,0,1),
                ('{unfinished:D}','p5',0,0,1,0,345,NULL,0,1);
            INSERT INTO RunExecutions (RunId,CompletedTicks) VALUES ('{existing:D}',111);
            """);

        await migrator.MigrateAsync(null, ct);
        await InitializeAsync(ct);
        IRunExecutionStore store = new SqliteFindingStore(ConnectionString);
        foreach (var id in new[] { finalized, expiredIncomplete, missingTimestamp, existing })
            Assert.True(await store.IsExecutionFinalizedAsync(id, ct));
        Assert.False(await store.IsExecutionFinalizedAsync(unfinished, ct));
        Assert.Equal(123L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{finalized:D}'"));
        Assert.Equal(234L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{expiredIncomplete:D}'"));
        Assert.Equal(0L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{missingTimestamp:D}'"));
        Assert.Equal(111L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{existing:D}'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name IN ('ModelProfiles','ModelCalls','ExecutionActivities','IX_ModelProfiles_Expiry')"));

        await migrator.MigrateAsync("20261205202635_InitialSqliteSchema", ct);
        foreach (var table in new[] { "ModelProfiles", "ModelCalls", "ExecutionActivities" })
            Assert.Equal(0L, Scalar($"SELECT COUNT(*) FROM {table}"));
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='IX_ModelProfiles_Expiry'"));
        Assert.Equal(4L, Scalar("SELECT COUNT(*) FROM RunExecutions"));
        await migrator.MigrateAsync(null, ct);
        Assert.Equal(4L, Scalar("SELECT COUNT(*) FROM RunExecutions"));
        Assert.Equal(111L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{existing:D}'"));
    }

    [Fact]
    public async Task Fix_checkpoint_upgrade_preserves_prior_rows_and_down_up_has_coherent_schema()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261205202636_DropModelProfiling", ct);
        var id = Guid.NewGuid();
        Execute($"INSERT INTO RunExecutions (RunId,CompletedTicks) VALUES ('{id:D}',123)");
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='FixContinuations'"));
        await migrator.MigrateAsync(null, ct);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='FixContinuations'"));
        Execute($"INSERT INTO FixContinuations VALUES ('{id:D}','selection','progress',0,0)");
        await InitializeAsync(ct);
        Assert.Equal(1L, Scalar("SELECT COUNT(*) FROM FixContinuations"));
        Assert.Equal(123L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{id:D}'"));
        await migrator.MigrateAsync("20261205202636_DropModelProfiling", ct);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM sqlite_master WHERE name='FixContinuations'"));
        await migrator.MigrateAsync(null, ct);
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM FixContinuations"));
        Assert.Equal(123L, Scalar($"SELECT CompletedTicks FROM RunExecutions WHERE RunId='{id:D}'"));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Decision_origin_upgrade_backfills_only_exact_human_labels_and_never_candidate_trust()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = Context();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261208135932_AddFixThreadScope", ct);
        var runId = Guid.NewGuid();
        var finding = new RichFinding { DedupeKey = "key", RuleId = "homoglyph/test", Title = "Issue", Severity = "high", Category = "security", Description = "Evidence" };
        var observation = FindingObservation.Create(finding) with
        {
            Validation = FindingValidationStatus.Accepted, ValidationReason = "anchor-in-diff", ValidationProvenance = "anchor-diff-validation",
            Verification = FindingVerificationStatus.Deterministic, VerificationReason = "deterministic-rule", VerificationProvenance = "homoglyph-analyzer",
        };
        var run = new ReviewRun(runId, new("o", "p", "r", 1), "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            true, [new("key", finding.RuleId, finding.Severity, finding.Title, null, null, null, FindingJson: observation.FindingJson)], FindingObservations: [observation]);
        // Seed the historical schema without asking the current EF model to query future columns.
        var observationJson = System.Text.Json.JsonSerializer.Serialize(run.FindingObservations, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)).Replace("'", "''", StringComparison.Ordinal);
        var findingJson = observation.FindingJson.Replace("'", "''", StringComparison.Ordinal);
        Execute($"INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,StartedAt,StartedAtUtcTicks,CompletedAt,Success,FindingObservationsJson) VALUES ('{runId.ToString("D").ToUpperInvariant()}','o','p','r',1,'head','Full','Review','2026-01-01',0,'2026-01-01',1,'{observationJson}'); INSERT INTO Findings (RunId,DedupeKey,RuleId,Severity,Title,Published,PublicationAttempted,FindingJson) VALUES ('{runId.ToString("D").ToUpperInvariant()}','key','homoglyph/test','high','Issue',0,0,'{findingJson}');");
        Execute("UPDATE Runs SET FindingObservationsJson = json_remove(FindingObservationsJson, '$[0].origin', '$[0].analyzerId')");
        foreach (var actor in new[] { "header-key", "dashboard-session", "policy:auto", "HEADER-KEY", "other" })
            Execute($"INSERT INTO FindingDecisions (RunId,FindingId,HeadSha,State,Reason,Actor,DecidedAt,Version) VALUES ('{runId.ToString("D").ToUpperInvariant()}', '{(actor == "header-key" ? observation.Id.ToString("N") : actor)}', 'head', 'Approved', NULL, '{actor}', '2026-01-01 00:00:00+00:00', 1)");
        await InitializeAsync(ct);
        await InitializeAsync(ct);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM FindingDecisions WHERE Origin='Human'"));
        Assert.Equal(3L, Scalar("SELECT COUNT(*) FROM FindingDecisions WHERE Origin='Unknown'"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM FindingDecisions WHERE Origin='Policy'"));
        var reopened = new SqliteFindingStore(ConnectionString);
        var restored = (await reopened.GetRunAsync(runId, ct))!;
        Assert.Equal(CandidateOrigin.Unknown, Assert.Single(restored.FindingObservations!).Origin);
        Assert.False(FindingEligibility.CanApprove(restored, observation.Id.ToString("N"), DecisionOrigin.Human));
        var decisions = await reopened.GetFindingDecisionsAsync(runId, ct);
        Assert.Equal(DecisionOrigin.Human, decisions.Single(d => d.Actor == "header-key").Origin);
        Assert.False(FindingEligibility.CanPublish(restored, observation.Id.ToString("N"), decisions.Single(d => d.Actor == "header-key")));
        Assert.Equal(DecisionOrigin.Unknown, decisions.Single(d => d.Actor == "policy:auto").Origin);
        Assert.False(db.Database.HasPendingModelChanges());
        await migrator.MigrateAsync("20261208135932_AddFixThreadScope", ct);
        Assert.Equal(5L, Scalar("SELECT COUNT(*) FROM FindingDecisions"));
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM pragma_table_info('FindingDecisions') WHERE name='Origin'"));
        await InitializeAsync(ct);
        Assert.Equal(2L, Scalar("SELECT COUNT(*) FROM FindingDecisions WHERE Origin='Human'"));
    }

    private long Scalar(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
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
            ["20261205202636_DropModelProfiling"] = typeof(DropModelProfiling).GetTypeInfo(),
            ["20261205202637_AddFixContinuations"] = typeof(AddFixContinuations).GetTypeInfo(),
            ["20261208135931_AddResolveReplyAttempt"] = typeof(AddResolveReplyAttempt).GetTypeInfo(),
            ["20261208135932_AddFixThreadScope"] = typeof(AddFixThreadScope).GetTypeInfo(),
            ["20261208135933_AddDecisionOrigin"] = typeof(AddDecisionOrigin).GetTypeInfo(),
            ["20261208135934_AddFindingPublicationIntent"] = typeof(AddFindingPublicationIntent).GetTypeInfo(),
            ["20261208135935_AddSourcePublication"] = typeof(AddSourcePublication).GetTypeInfo(),
            ["20261208135935_Probe"] = typeof(ProbeMigration).GetTypeInfo(),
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
        public override string LastMigrationId => "20261208135935_Probe";
    }

    [Migration("20261208135935_Probe")]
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

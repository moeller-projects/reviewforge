using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Infrastructure.Persistence.Migrations;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>Adopts recognized unversioned databases once, then applies pending EF migrations.</summary>
internal static class SqliteSchemaInitializer
{
    internal static void Initialize(FindingStoreDbContext db, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        UpgradeLegacy(db, timeout.Token);
        // SQLite migration locks can survive a killed process; never hang startup indefinitely.
        db.Database.MigrateAsync(timeout.Token).GetAwaiter().GetResult();
    }

    private static void UpgradeLegacy(FindingStoreDbContext db, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = (SqliteConnection) db.Database.GetDbConnection();
        var originalTimeout = connection.DefaultTimeout;
        connection.DefaultTimeout = 1; // Bound each synchronous lock wait so cancellation can be observed.
        try
        {
            db.Database.OpenConnection();
            ct.ThrowIfCancellationRequested();
            using var transaction = connection.BeginTransaction(deferred: false);
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='__EFMigrationsHistory'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) != 0)
            {
                cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
                var applied = new List<string>();
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read()) applied.Add(reader.GetString(0));
                if (!applied.SequenceEqual(db.Database.GetMigrations().Take(applied.Count), StringComparer.Ordinal))
                    throw new InvalidOperationException("The database migration history is newer than or incompatible with this binary.");
                if (applied.Count > 0) { ct.ThrowIfCancellationRequested(); transaction.Commit(); return; }
            }
            if (!LegacySqliteSchemaValidator.Validate(connection, transaction, ct))
            {
                ct.ThrowIfCancellationRequested();
                transaction.Commit();
                return;
            }
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Runs'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = InitialSqliteSchema.CreateSql;
                cmd.ExecuteNonQuery();
            }

            // Frozen compatibility path for databases created before EF migration history.
            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name = 'Pipeline'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Runs ADD COLUMN Pipeline TEXT NOT NULL DEFAULT 'Review'";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name = 'LastObservedCommentAt'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Runs ADD COLUMN LastObservedCommentAt TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name = 'DiagnosticsJson'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Runs ADD COLUMN DiagnosticsJson TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name = 'FindingObservationsJson'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Runs ADD COLUMN FindingObservationsJson TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('Findings') WHERE name = 'AppliedFixJson'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Findings ADD COLUMN AppliedFixJson TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Findings') WHERE name = 'FindingJson'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Findings ADD COLUMN FindingJson TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Findings') WHERE name = 'Published'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Findings ADD COLUMN Published INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Findings') WHERE name = 'PublicationAttempted'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Findings ADD COLUMN PublicationAttempted INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText =
                "CREATE TABLE IF NOT EXISTS \"ResolveActions\" (" +
                "\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_ResolveActions\" PRIMARY KEY AUTOINCREMENT, " +
                "\"RunId\" TEXT NOT NULL, \"Org\" TEXT NOT NULL, \"Project\" TEXT NOT NULL, " +
                "\"RepositoryId\" TEXT NOT NULL, \"PrId\" INTEGER NOT NULL, \"ThreadId\" INTEGER NOT NULL, " +
                "\"Verdict\" TEXT NOT NULL, \"Outcome\" TEXT NOT NULL, \"CommitSha\" TEXT NULL, " +
                "\"ReplyPosted\" INTEGER NOT NULL, \"CreatedAt\" TEXT NOT NULL, \"ReplyText\" TEXT NULL); " +
                "CREATE UNIQUE INDEX IF NOT EXISTS \"IX_ResolveActions_Pr_Thread\" ON " +
                "\"ResolveActions\" (\"Org\", \"Project\", \"RepositoryId\", \"PrId\", \"ThreadId\");";
            cmd.ExecuteNonQuery();
            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('ResolveActions') WHERE name = 'ReplyText'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE ResolveActions ADD COLUMN ReplyText TEXT NULL";
                cmd.ExecuteNonQuery();
            }

            // Databases created before CommitOnHead have no PushedFixes table.
            cmd.CommandText =
                "CREATE TABLE IF NOT EXISTS \"PushedFixes\" (" +
                "\"Id\" INTEGER NOT NULL CONSTRAINT \"PK_PushedFixes\" PRIMARY KEY AUTOINCREMENT, " +
                "\"RunId\" TEXT NOT NULL, \"Org\" TEXT NOT NULL, \"Project\" TEXT NOT NULL, " +
                "\"RepositoryId\" TEXT NOT NULL, \"PrId\" INTEGER NOT NULL, " +
                "\"DedupeKey\" TEXT NOT NULL, \"CommitSha\" TEXT NOT NULL, \"CommitSubject\" TEXT NOT NULL, " +
                "\"ThreadId\" INTEGER NULL, \"Pushed\" INTEGER NOT NULL DEFAULT 1, " +
                "\"AiDrafted\" INTEGER NOT NULL DEFAULT 0, \"ReplyPosted\" INTEGER NOT NULL, " +
                "\"CreatedAt\" TEXT NOT NULL); " +
                "CREATE INDEX IF NOT EXISTS \"IX_PushedFixes_Org_Project_RepositoryId_PrId\" ON " +
                "\"PushedFixes\" (\"Org\", \"Project\", \"RepositoryId\", \"PrId\");";
            cmd.ExecuteNonQuery();

            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('PushedFixes') WHERE name = 'Pushed'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                // Pre-two-phase rows were written only after a successful push — Pushed=1
                // preserves their reconciliation eligibility.
                cmd.CommandText = "ALTER TABLE PushedFixes ADD COLUMN Pushed INTEGER NOT NULL DEFAULT 1";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText =
                "SELECT COUNT(*) FROM pragma_table_info('PushedFixes') WHERE name = 'AiDrafted'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE PushedFixes ADD COLUMN AiDrafted INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
                // Commanded (thread-keyed) fixes of earlier builds were always AI-drafted.
                cmd.CommandText = "UPDATE PushedFixes SET AiDrafted = 1 WHERE DedupeKey LIKE 'thread-%'";
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS FindingDecisions (
                    RunId TEXT NOT NULL, FindingId TEXT NOT NULL, HeadSha TEXT NOT NULL,
                    State TEXT NOT NULL, Reason TEXT NULL, Actor TEXT NOT NULL,
                    DecidedAt TEXT NOT NULL, Version INTEGER NOT NULL CHECK (Version > 0));
                CREATE UNIQUE INDEX IF NOT EXISTS IX_FindingDecisions_RunId_FindingId_Version
                    ON FindingDecisions (RunId, FindingId, Version);
                """;
            cmd.ExecuteNonQuery();

            cmd.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Runs') WHERE name = 'StartedAtUtcTicks'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = "ALTER TABLE Runs ADD COLUMN StartedAtUtcTicks INTEGER NOT NULL DEFAULT 0";
                cmd.ExecuteNonQuery();
                // One-time additive upgrade: parse original offsets at full .NET precision.
                // Never derive ticks via SQLite's millisecond-rounded date functions.
                var sortKeys = new List<(string Id, long Ticks)>();
                cmd.CommandText = "SELECT Id,StartedAt FROM Runs";
                using (var reader = cmd.ExecuteReader())
                    while (reader.Read())
                    {
                        ct.ThrowIfCancellationRequested();
                        sortKeys.Add((reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1).UtcTicks));
                    }
                foreach (var (id, ticks) in sortKeys)
                {
                    ct.ThrowIfCancellationRequested();
                    cmd.CommandText = "UPDATE Runs SET StartedAtUtcTicks=$ticks WHERE Id=$id";
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("$ticks", ticks);
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
                cmd.Parameters.Clear();
            }
            cmd.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_Runs_HistoryTicks ON Runs (StartedAtUtcTicks DESC, Id DESC);
                CREATE INDEX IF NOT EXISTS IX_Runs_PrHistoryTicks ON Runs (Org,Project,RepositoryId,PrId,StartedAtUtcTicks DESC,Id DESC);
                """;
            cmd.ExecuteNonQuery();
            foreach (var (column, definition) in new[] { ("Trigger", "TEXT NULL"), ("Kind", "TEXT NULL"), ("ForceReview", "INTEGER NOT NULL DEFAULT 0") })
            {
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='QueuedRuns'";
                if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) break;
                cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('QueuedRuns') WHERE name='{column}'";
                if (Convert.ToInt32(cmd.ExecuteScalar()) != 0) continue;
                cmd.CommandText = $"ALTER TABLE QueuedRuns ADD COLUMN {column} {definition}";
                cmd.ExecuteNonQuery();
            }
            ct.ThrowIfCancellationRequested();
            cmd.CommandText = InitialSqliteSchema.CreateSql;
            cmd.ExecuteNonQuery();
            ct.ThrowIfCancellationRequested();
            transaction.Commit();
        }
        finally
        {
            db.Database.CloseConnection();
            connection.DefaultTimeout = originalTimeout;
        }
    }
}

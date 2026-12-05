using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>Creates the store schema and atomically upgrades databases from earlier versions.</summary>
internal static class SqliteSchemaInitializer
{
    private const string ModelProfileSchema = """
        CREATE TABLE IF NOT EXISTS ModelProfiles (
            RunId TEXT NOT NULL PRIMARY KEY, ProfileId TEXT NOT NULL,
            ObservedCalls INTEGER NOT NULL, Truncated INTEGER NOT NULL,
            Incomplete INTEGER NOT NULL, Finalized INTEGER NOT NULL,
            CompletedTicks INTEGER NULL, ExpiresTicks INTEGER NULL, Expired INTEGER NOT NULL DEFAULT 0,
            SchemaVersion INTEGER NOT NULL, SummaryJson TEXT NULL);
        CREATE TABLE IF NOT EXISTS ModelCalls (
            RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, CallId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
            PRIMARY KEY (RunId, Sequence), UNIQUE (CallId));
        CREATE TABLE IF NOT EXISTS ExecutionActivities (
            RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, ActivityId TEXT NOT NULL, MetadataJson TEXT NOT NULL,
            PRIMARY KEY (RunId, Sequence), UNIQUE (ActivityId));
        CREATE INDEX IF NOT EXISTS IX_ModelProfiles_Expiry ON ModelProfiles (Expired, ExpiresTicks);
        """;

    private const string ExecutionSchema = """
        CREATE TABLE IF NOT EXISTS RunExecutions (
            RunId TEXT NOT NULL PRIMARY KEY, CompletedTicks INTEGER NOT NULL);
        """;

    internal static void Initialize(FindingStoreDbContext db)
    {
        // The shared database file may already exist with only the queue schema (durable
        // queue mode) or be brand new. EnsureCreated() is a no-op once ANY table exists,
        // so create the store schema explicitly whenever the Runs table is missing.
        var connection = (SqliteConnection) db.Database.GetDbConnection();
        db.Database.OpenConnection();
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'Runs'";
            if (Convert.ToInt32(cmd.ExecuteScalar()) == 0)
            {
                cmd.CommandText = db.Database.GenerateCreateScript();
                cmd.ExecuteNonQuery();
            }

            // EnsureCreated never alters existing tables. Guard every additive schema change
            // so databases created by earlier versions remain readable.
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

            // Databases created before CommitOnHead have no PushedFixes table at all —
            // GenerateCreateScript only runs for brand-new databases.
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
                    while (reader.Read()) sortKeys.Add((reader.GetString(0), reader.GetFieldValue<DateTimeOffset>(1).UtcTicks));
                foreach (var (id, ticks) in sortKeys)
                {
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
            cmd.CommandText = ModelProfileSchema;
            cmd.ExecuteNonQuery();
            cmd.CommandText = ExecutionSchema;
            cmd.ExecuteNonQuery();
            transaction.Commit();
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }
}

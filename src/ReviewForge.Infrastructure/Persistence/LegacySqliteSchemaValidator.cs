using Microsoft.Data.Sqlite;
using ReviewForge.Infrastructure.Persistence.Migrations;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>Recognizes supported unversioned schemas before the one-time additive upgrade.</summary>
internal static class LegacySqliteSchemaValidator
{
    private static readonly IReadOnlyDictionary<string, string[]> OptionalLegacyColumns = new Dictionary<string, string[]>
    {
        ["Runs"] = ["Pipeline", "LastObservedCommentAt", "DiagnosticsJson", "FindingObservationsJson", "StartedAtUtcTicks"],
        ["Findings"] = ["AppliedFixJson", "FindingJson", "Published", "PublicationAttempted"],
        ["PushedFixes"] = ["Pushed", "AiDrafted"],
        ["ResolveActions"] = ["ReplyText"],
        ["QueuedRuns"] = ["Trigger", "Kind", "ForceReview"],
    };

    internal static bool Validate(SqliteConnection connection, SqliteTransaction transaction, CancellationToken ct)
    {
        using var tables = connection.CreateCommand();
        tables.Transaction = transaction;
        tables.CommandText = "SELECT name FROM sqlite_master WHERE type IN ('table','view') AND name NOT LIKE 'sqlite_%' AND name NOT IN ('__EFMigrationsHistory','__EFMigrationsLock')";
        var names = new List<string>();
        using (var reader = tables.ExecuteReader())
            while (reader.Read()) names.Add(reader.GetString(0));
        if (names.Count == 0) return false;
        if (names.Contains("Runs") != names.Contains("Findings")
            || (!names.Contains("Runs") && names.Any(n => n is not ("QueuedRuns" or "SessionTranscripts" or "SessionTranscriptMessages"))))
            throw new InvalidOperationException("Unrecognized legacy ReviewForge database. Restore a supported schema before migration.");

        // The reference is frozen with the initial migration, never the application's future model.
        using var reference = new SqliteConnection("Data Source=:memory:");
        reference.Open();
        using var create = reference.CreateCommand();
        // Retired tables are recognized only in this in-memory reference; never create/read/drop them in the live file.
        create.CommandText = InitialSqliteSchema.CreateSql + """
            CREATE TABLE SessionTranscripts (
                RunId TEXT NOT NULL PRIMARY KEY, State TEXT NOT NULL, ExpiresTicks INTEGER NOT NULL, HeaderJson TEXT NOT NULL);
            CREATE TABLE SessionTranscriptMessages (
                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, MessageJson TEXT NOT NULL, PRIMARY KEY (RunId, Sequence));
            """;
        create.ExecuteNonQuery();
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var expected = Columns(reference, null, name);
            var actual = Columns(connection, transaction, name);
            var optional = OptionalLegacyColumns.GetValueOrDefault(name) ?? [];
            if (expected.Count == 0 || actual.Any(c => !expected.TryGetValue(c.Key, out var value)
                    || !string.Equals(c.Value.Type, value.Type, StringComparison.OrdinalIgnoreCase)
                    || c.Value.Key != value.Key || (value.Key == 0 && c.Value.NotNull != value.NotNull))
                || expected.Keys.Except(actual.Keys).Any(c => !optional.Contains(c, StringComparer.Ordinal)))
                throw new InvalidOperationException($"Unsupported legacy schema for table '{name}'; migration was not applied.");
        }
        using var indexes = reference.CreateCommand();
        indexes.CommandText = "SELECT name FROM sqlite_master WHERE type='index'";
        var indexNames = new List<string>();
        using (var reader = indexes.ExecuteReader())
            while (reader.Read()) indexNames.Add(reader.GetString(0));
        using var uniqueIndexes = connection.CreateCommand();
        uniqueIndexes.Transaction = transaction;
        uniqueIndexes.CommandText = """
            SELECT m.name FROM sqlite_master m JOIN pragma_index_list(m.tbl_name) l ON l.name=m.name
            WHERE m.type='index' AND l."unique"=1
            """;
        using (var reader = uniqueIndexes.ExecuteReader())
            while (reader.Read())
                if (!indexNames.Contains(reader.GetString(0), StringComparer.Ordinal))
                    throw new InvalidOperationException("Unexpected unique index in legacy database; migration was not applied.");
        foreach (var index in indexNames)
        {
            ct.ThrowIfCancellationRequested();
            var actual = IndexSignature(connection, transaction, index);
            if (actual.Count > 0 && !actual.SequenceEqual(IndexSignature(reference, null, index), StringComparer.Ordinal))
                throw new InvalidOperationException($"Unsupported legacy index '{index}'; migration was not applied.");
        }
        return true;
    }

    private static List<string> IndexSignature(SqliteConnection connection, SqliteTransaction? transaction, string index)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT m.tbl_name,l."unique",x.name,x."desc",x.coll,l.partial
            FROM sqlite_master m JOIN pragma_index_list(m.tbl_name) l ON l.name=m.name
            JOIN pragma_index_xinfo(m.name) x ON x."key"=1
            WHERE m.type='index' AND m.name=$index ORDER BY x.seqno
            """;
        command.Parameters.AddWithValue("$index", index);
        var signature = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) signature.Add(string.Join('|', Enumerable.Range(0, 6).Select(i => reader.GetValue(i).ToString())));
        return signature;
    }

    private static Dictionary<string, (string Type, bool NotNull, long Key)> Columns(
        SqliteConnection connection, SqliteTransaction? transaction, string table)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT name,type,\"notnull\",pk FROM pragma_table_info($table)";
        command.Parameters.AddWithValue("$table", table);
        var result = new Dictionary<string, (string, bool, long)>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read()) result.Add(reader.GetString(0), (reader.GetString(1), reader.GetBoolean(2), reader.GetInt64(3)));
        return result;
    }
}

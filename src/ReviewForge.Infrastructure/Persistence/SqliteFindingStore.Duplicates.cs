using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore : IFindingDuplicateStore
{
    private const string DuplicateSchema = """
        CREATE TABLE IF NOT EXISTS FindingDuplicateAssessments (
            RunId TEXT NOT NULL REFERENCES Runs(Id) ON DELETE CASCADE,
            FindingId TEXT NOT NULL, HeadSha TEXT NOT NULL, Status TEXT NOT NULL,
            ThreadIdsJson TEXT NOT NULL, Reason TEXT NOT NULL, CheckedAt TEXT NOT NULL,
            PRIMARY KEY (RunId, FindingId, HeadSha));
        CREATE TABLE IF NOT EXISTS FindingDuplicateOverrides (
            RunId TEXT NOT NULL REFERENCES Runs(Id) ON DELETE CASCADE,
            FindingId TEXT NOT NULL, HeadSha TEXT NOT NULL, Actor TEXT NOT NULL, CreatedAt TEXT NOT NULL,
            PRIMARY KEY (RunId, FindingId, HeadSha));
        """;

    public async Task<IReadOnlyList<FindingDuplicateAssessment>> GetAssessmentsAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = ((SqliteConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = "SELECT FindingId,HeadSha,Status,ThreadIdsJson,Reason,CheckedAt FROM FindingDuplicateAssessments WHERE RunId=$run ORDER BY FindingId,HeadSha";
        command.Parameters.AddWithValue("$run", runId);
        var result = new List<FindingDuplicateAssessment>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(runId, reader.GetString(0), reader.GetString(1),
                Enum.Parse<FindingDuplicateStatus>(reader.GetString(2)), JsonSerializer.Deserialize<int[]>(reader.GetString(3))!,
                reader.GetString(4), reader.GetFieldValue<DateTimeOffset>(5)));
        return result;
    }

    public async Task<IReadOnlyList<FindingDuplicateOverride>> GetOverridesAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = ((SqliteConnection)db.Database.GetDbConnection()).CreateCommand();
        command.CommandText = "SELECT FindingId,HeadSha,Actor,CreatedAt FROM FindingDuplicateOverrides WHERE RunId=$run ORDER BY FindingId,HeadSha";
        command.Parameters.AddWithValue("$run", runId);
        var result = new List<FindingDuplicateOverride>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(runId, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetFieldValue<DateTimeOffset>(3)));
        return result;
    }

    public async Task SaveAssessmentsAsync(IReadOnlyList<FindingDuplicateAssessment> assessments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assessments);
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var transaction = connection.BeginTransaction(deferred: false);
        foreach (var value in assessments)
        {
            await ValidateDuplicateHeadAsync(connection, transaction, value.RunId, value.HeadSha, ct).ConfigureAwait(false);
            ArgumentException.ThrowIfNullOrWhiteSpace(value.FindingId);
            ArgumentNullException.ThrowIfNull(value.ThreadIds);
            ArgumentNullException.ThrowIfNull(value.Reason);
            if (!Enum.IsDefined(value.Status)) throw new ArgumentOutOfRangeException(nameof(assessments));
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO FindingDuplicateAssessments (RunId,FindingId,HeadSha,Status,ThreadIdsJson,Reason,CheckedAt)
                VALUES ($run,$finding,$head,$status,$threads,$reason,$at)
                ON CONFLICT (RunId,FindingId,HeadSha) DO UPDATE SET
                    Status=excluded.Status,ThreadIdsJson=excluded.ThreadIdsJson,Reason=excluded.Reason,CheckedAt=excluded.CheckedAt
                """;
            command.Parameters.AddWithValue("$run", value.RunId);
            command.Parameters.AddWithValue("$finding", value.FindingId);
            command.Parameters.AddWithValue("$head", value.HeadSha);
            command.Parameters.AddWithValue("$status", value.Status.ToString());
            command.Parameters.AddWithValue("$threads", JsonSerializer.Serialize(value.ThreadIds));
            command.Parameters.AddWithValue("$reason", value.Reason);
            command.Parameters.AddWithValue("$at", value.CheckedAt);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveOverrideAsync(FindingDuplicateOverride value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.FindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Actor);
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await using var transaction = connection.BeginTransaction(deferred: false);
        await ValidateDuplicateHeadAsync(connection, transaction, value.RunId, value.HeadSha, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO FindingDuplicateOverrides (RunId,FindingId,HeadSha,Actor,CreatedAt)
            VALUES ($run,$finding,$head,$actor,$at)
            ON CONFLICT (RunId,FindingId,HeadSha) DO UPDATE SET Actor=excluded.Actor,CreatedAt=excluded.CreatedAt
            """;
        command.Parameters.AddWithValue("$run", value.RunId);
        command.Parameters.AddWithValue("$finding", value.FindingId);
        command.Parameters.AddWithValue("$head", value.HeadSha);
        command.Parameters.AddWithValue("$actor", value.Actor);
        command.Parameters.AddWithValue("$at", value.CreatedAt);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task ValidateDuplicateHeadAsync(SqliteConnection connection, SqliteTransaction transaction,
        Guid runId, string headSha, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT HeadSha FROM Runs WHERE Id=$run";
        command.Parameters.AddWithValue("$run", runId);
        var head = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (head is null || !string.Equals(head, headSha, StringComparison.Ordinal))
            throw new ArgumentException("Duplicate assessment run or revision does not match a stored run.");
    }
}

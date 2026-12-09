using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore : IRunExecutionStore
{
    private static DbCommand RawCommand(DbConnection connection, DbTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value ?? DBNull.Value;
            command.Parameters.Add(parameter);
        }
        return command;
    }

    public async Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        // The worker separately validates the run row.
        await using var command = RawCommand(db.Database.GetDbConnection(), null, """
            SELECT EXISTS(SELECT 1 FROM RunExecutions WHERE RunId=$run)
            """, ("$run", runId.ToString("D")));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0;
    }

    public async Task FinalizeExecutionAsync(Guid runId, DateTimeOffset completedAt, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = RawCommand(db.Database.GetDbConnection(), null, """
            INSERT OR IGNORE INTO RunExecutions (RunId,CompletedTicks) VALUES ($run,$completed)
            """, ("$run", runId.ToString("D")), ("$completed", completedAt.UtcTicks));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

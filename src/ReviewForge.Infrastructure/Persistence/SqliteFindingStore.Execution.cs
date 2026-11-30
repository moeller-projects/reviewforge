using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore : IRunExecutionStore
{
    private const string ExecutionSchema = """
        CREATE TABLE IF NOT EXISTS RunExecutions (
            RunId TEXT NOT NULL PRIMARY KEY, CompletedTicks INTEGER NOT NULL);
        """;

    public async Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        // Legacy finalized profiles also represent committed execution completion. Expired or
        // empty payloads do not change that fact. The worker separately validates the run row.
        await using var command = ProfileCommand(db.Database.GetDbConnection(), null, """
            SELECT EXISTS(SELECT 1 FROM RunExecutions WHERE RunId=$run)
                OR EXISTS(SELECT 1 FROM ModelProfiles WHERE RunId=$run AND Finalized=1)
            """, ("$run", runId.ToString("D")));
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0;
    }

    public async Task FinalizeExecutionAsync(Guid runId, DateTimeOffset completedAt, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var command = ProfileCommand(db.Database.GetDbConnection(), null, """
            INSERT OR IGNORE INTO RunExecutions (RunId,CompletedTicks) VALUES ($run,$completed)
            """, ("$run", runId.ToString("D")), ("$completed", completedAt.UtcTicks));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}

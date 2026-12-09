using System.Collections.Immutable;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore : IFixContinuationStore
{
    public async Task<FixContinuation?> GetFixContinuationAsync(Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        return await ReadFixContinuationAsync(db.Database.GetDbConnection(), null, runId, ct).ConfigureAwait(false);
    }

    public async Task<FixContinuation> CreateFixContinuationAsync(FixContinuationSelection selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var initial = FixContinuation.Create(selection);
        await using var db = CreateContext();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        if (selection.SourceReview is not null)
        {
            await using var authority = RawCommand(connection, transaction,
                "SELECT COUNT(*) FROM SourcePublications WHERE RunId=$run", ("$run", selection.RunId.ToString("D")));
            if (Convert.ToInt64(await authority.ExecuteScalarAsync(ct).ConfigureAwait(false)) != 0)
                throw new InvalidOperationException("Run-owned source authority cannot coexist with legacy source work.");
        }
        if (selection.SourcePublicationRunId is not null)
            selection.ValidateSourceReference(await ReadReferencedSourceAsync(connection, transaction, selection.RunId, ct).ConfigureAwait(false));
        var selectionJson = JsonSerializer.Serialize(selection);
        await using var insert = RawCommand(connection, transaction, """
            INSERT OR IGNORE INTO FixContinuations (RunId,SelectionJson,ProgressJson,Revision,Completed)
            VALUES ($run,$selection,$progress,0,0)
            """, ("$run", selection.RunId.ToString("D")), ("$selection", selectionJson),
            ("$progress", JsonSerializer.Serialize(initial.Progress)));
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var current = (await ReadFixContinuationAsync(connection, transaction, selection.RunId, ct).ConfigureAwait(false))!;
        if (JsonSerializer.Serialize(current.Selection) != selectionJson)
            throw new InvalidOperationException("Fix continuation selection is immutable.");
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return current;
    }

    public async Task<FixContinuation> AdvanceFixContinuationAsync(Guid runId, long expectedRevision, string key,
        FixContinuationProgress next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await using var db = CreateContext();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var transaction = connection.BeginTransaction(deferred: false);
        var current = await ReadFixContinuationAsync(connection, transaction, runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Fix continuation does not exist.");
        var advanced = current.Advance(expectedRevision, key, next);
        await using var update = RawCommand(connection, transaction, """
            UPDATE FixContinuations SET ProgressJson=$progress, Revision=$revision, Completed=$complete
            WHERE RunId=$run AND Revision=$expected
            """, ("$run", runId.ToString("D")), ("$progress", JsonSerializer.Serialize(advanced.Progress)),
            ("$revision", advanced.Revision), ("$complete", advanced.IsComplete ? 1 : 0), ("$expected", expectedRevision));
        if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Fix continuation revision conflict.");
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return advanced;
    }

    private static async Task<FixContinuation?> ReadFixContinuationAsync(DbConnection connection, DbTransaction? transaction,
        Guid runId, CancellationToken ct)
    {
        await using var command = RawCommand(connection, transaction, """
            SELECT SelectionJson,ProgressJson,Revision,Completed FROM FixContinuations WHERE RunId=$run
            """, ("$run", runId.ToString("D")));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
        var selection = JsonSerializer.Deserialize<FixContinuationSelection>(reader.GetString(0))
            ?? throw new JsonException("Missing fix continuation selection.");
        var result = new FixContinuation(selection, reader.GetInt64(2),
            JsonSerializer.Deserialize<ImmutableArray<FixContinuationProgress>>(reader.GetString(1)));
        result.Validate();
        if (selection.RunId != runId || result.IsComplete != reader.GetBoolean(3))
            throw new InvalidOperationException("Inconsistent fix continuation identity or completion.");
        await reader.DisposeAsync().ConfigureAwait(false);
        if (selection.SourcePublicationRunId is not null)
            selection.ValidateSourceReference(await ReadReferencedSourceAsync(connection, transaction, runId, ct).ConfigureAwait(false));
        return result;
    }

    private static async Task<SourcePublicationEnvelope?> ReadReferencedSourceAsync(DbConnection connection,
        DbTransaction? transaction, Guid runId, CancellationToken ct)
    {
        await using var command = RawCommand(connection, transaction,
            "SELECT EnvelopeJson FROM SourcePublications WHERE RunId=$run", ("$run", runId.ToString("D")));
        var json = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
        if (json is null) return null;
        var source = JsonSerializer.Deserialize<SourcePublicationEnvelope>(json, ObservationJsonOptions)
            ?? throw new JsonException("Missing referenced source.");
        source.Validate();
        return source;
    }
}

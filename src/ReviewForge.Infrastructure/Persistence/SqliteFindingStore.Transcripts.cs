using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Transcripts;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore : ISessionTranscriptStore
{
    private const string TranscriptSchema = """
        CREATE TABLE IF NOT EXISTS SessionTranscripts (
            RunId TEXT NOT NULL PRIMARY KEY, State TEXT NOT NULL, ExpiresTicks INTEGER NOT NULL,
            HeaderJson TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS SessionTranscriptMessages (
            RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, MessageJson TEXT NOT NULL,
            PRIMARY KEY (RunId, Sequence));
        CREATE INDEX IF NOT EXISTS IX_SessionTranscripts_Expires ON SessionTranscripts(ExpiresTicks);
        """;

    public async Task FinalizeTranscriptAsync(TranscriptSnapshot transcript, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var header = ProfileCommand(db.Database.GetDbConnection(), transaction, """
            INSERT OR IGNORE INTO SessionTranscripts(RunId,State,ExpiresTicks,HeaderJson) VALUES($run,$state,$expires,$json)
            """, ("$run", transcript.RunId.ToString("D")), ("$state", transcript.State),
            ("$expires", transcript.ExpiresAt.UtcTicks), ("$json", JsonSerializer.Serialize(transcript with { Messages = [] })));
        if (await header.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 0)
        {
            foreach (var message in transcript.Messages)
            {
                await using var insert = ProfileCommand(db.Database.GetDbConnection(), transaction, """
                    INSERT INTO SessionTranscriptMessages(RunId,Sequence,MessageJson) VALUES($run,$sequence,$json)
                    """, ("$run", transcript.RunId.ToString("D")), ("$sequence", message.Sequence), ("$json", JsonSerializer.Serialize(message)));
                await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task AppendTranscriptAsync(TranscriptSnapshot snapshot, CancellationToken ct)
    {
        if (!await IsExecutionFinalizedAsync(snapshot.RunId, ct).ConfigureAwait(false) &&
            (await GetRunAsync(snapshot.RunId, ct).ConfigureAwait(false))?.CompletedAt is null)
            throw new InvalidOperationException("Transcript actions require a completed execution.");
        var now = DateTimeOffset.UtcNow;
        if (!TranscriptAppend.CanAppend(snapshot, now)) return;
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = snapshot.RunId.ToString("D");
        var original = snapshot with { State = "no-agent-session", Sessions = [], Messages = [], Truncated = false, Incomplete = false };
        await using (var header = ProfileCommand(db.Database.GetDbConnection(), transaction,
            "SELECT ExpiresTicks,HeaderJson,State FROM SessionTranscripts WHERE RunId=$run", ("$run", run)))
        await using (var reader = await header.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (reader.GetInt64(0) <= now.UtcTicks || reader.GetString(2) is "disabled" or "expired") return;
                original = JsonSerializer.Deserialize<TranscriptSnapshot>(reader.GetString(1))!;
                if (!TranscriptAppend.CanAppend(original, now)) return;
            }
        }
        var messages = new List<TranscriptMessage>();
        await using (var rows = ProfileCommand(db.Database.GetDbConnection(), transaction,
            "SELECT MessageJson FROM SessionTranscriptMessages WHERE RunId=$run ORDER BY Sequence", ("$run", run)))
        await using (var reader = await rows.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                messages.Add(JsonSerializer.Deserialize<TranscriptMessage>(reader.GetString(0))!);
        original = original with { Messages = messages };
        var merged = TranscriptAppend.Merge(original, snapshot, now);
        await using (var header = ProfileCommand(db.Database.GetDbConnection(), transaction, """
            INSERT INTO SessionTranscripts(RunId,State,ExpiresTicks,HeaderJson) VALUES($run,$state,$expires,$json)
            ON CONFLICT(RunId) DO UPDATE SET State=excluded.State,HeaderJson=excluded.HeaderJson
            """, ("$run", run), ("$state", merged.State), ("$expires", merged.ExpiresAt.UtcTicks),
            ("$json", JsonSerializer.Serialize(merged with { Messages = [] }))))
            await header.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        foreach (var message in merged.Messages.Skip(messages.Count))
        {
            await using var insert = ProfileCommand(db.Database.GetDbConnection(), transaction, """
                INSERT INTO SessionTranscriptMessages(RunId,Sequence,MessageJson) VALUES($run,$sequence,$json)
                """, ("$run", run), ("$sequence", message.Sequence), ("$json", JsonSerializer.Serialize(message)));
            await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<TranscriptPage> ReadTranscriptAsync(Guid runId, long afterSequence, int count, DateTimeOffset now, CancellationToken ct)
    {
        if (afterSequence < 0 || count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var header = ProfileCommand(db.Database.GetDbConnection(), transaction,
            "SELECT ExpiresTicks, HeaderJson, State FROM SessionTranscripts WHERE RunId=$run", ("$run", runId.ToString("D")));
        TranscriptSnapshot snapshot;
        await using (var reader = await header.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return new("legacy-not-recorded", runId, [], []);
            if (reader.GetString(2) == "disabled") return new("disabled", runId, [], []);
            if (reader.GetInt64(0) <= now.UtcTicks || reader.GetString(2) == "expired") return new("expired", runId, [], []);
            snapshot = JsonSerializer.Deserialize<TranscriptSnapshot>(reader.GetString(1))!;
        }
        var messages = new List<TranscriptMessage>();
        long? next = null;
        await using var rows = ProfileCommand(db.Database.GetDbConnection(), transaction, """
            SELECT MessageJson FROM SessionTranscriptMessages WHERE RunId=$run AND Sequence>$after ORDER BY Sequence LIMIT $count
            """, ("$run", runId.ToString("D")), ("$after", afterSequence), ("$count", count + 1));
        await using (var reader = await rows.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var message = JsonSerializer.Deserialize<TranscriptMessage>(reader.GetString(0))!;
                if (messages.Count == count) { next = messages[^1].Sequence; break; }
                messages.Add(message);
                var candidate = TranscriptPages.Create(snapshot, messages, null);
                if (JsonSerializer.SerializeToUtf8Bytes(candidate).Length > TranscriptPages.MaxPageBytes)
                { messages.RemoveAt(messages.Count - 1); next = messages[^1].Sequence; break; }
            }
        }
        return TranscriptPages.Create(snapshot, messages, next);
    }

    public async Task<int> ExpireTranscriptsAsync(DateTimeOffset now, int batchSize, CancellationToken ct)
    {
        if (batchSize is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(batchSize));
        await using var db = CreateContext();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        await using var transaction = await db.Database.GetDbConnection().BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var delete = ProfileCommand(db.Database.GetDbConnection(), transaction, """
            DELETE FROM SessionTranscriptMessages WHERE RunId IN
            (SELECT RunId FROM SessionTranscripts WHERE ExpiresTicks<=$now AND State NOT IN ('expired','disabled') LIMIT $count)
            """, ("$now", now.UtcTicks), ("$count", batchSize));
        await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await using var mark = ProfileCommand(db.Database.GetDbConnection(), transaction, """
            UPDATE SessionTranscripts SET State='expired', HeaderJson='{}' WHERE RunId IN
            (SELECT RunId FROM SessionTranscripts WHERE ExpiresTicks<=$now AND State NOT IN ('expired','disabled') LIMIT $count)
            """, ("$now", now.UtcTicks), ("$count", batchSize));
        var result = await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }
}

using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>
/// SQLite-backed durable review queue on the store's database file. Enqueue, claim, renew,
/// and acknowledgement serialize through immediate transactions. Each dequeue has a unique
/// attempt token; expiry permits recovery, while renewal and acknowledgement are fenced by
/// that token. Poll-based dequeue: competing consumers never double-claim a live row.
/// </summary>
public sealed class SqliteReviewQueue : IReviewQueue
{
    private readonly string _ConnectionString;
    private readonly int _Capacity;
    private readonly TimeProvider _Clock;
    private readonly TimeSpan _ClaimTtl;
    private readonly TimeSpan _PollInterval;
    private readonly string _Pragmas;

    public SqliteReviewQueue(
        string connectionString,
        int capacity = 100,
        TimeProvider? clock = null,
        TimeSpan? claimTtl = null,
        TimeSpan? pollInterval = null,
        StoreJournalMode journalMode = StoreJournalMode.Wal)
    {
        _ConnectionString = connectionString;
        _Capacity = capacity;
        _Clock = clock ?? TimeProvider.System;
        _ClaimTtl = claimTtl ?? TimeSpan.FromMinutes(10);
        _PollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
        // Mirror SqliteConnectionPragmasInterceptor: WAL pairs with synchronous=NORMAL;
        // Delete keeps FULL durability for filesystems without POSIX advisory locks.
        _Pragmas = journalMode == StoreJournalMode.Wal
            ? "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;"
            : "PRAGMA busy_timeout=5000; PRAGMA journal_mode=DELETE;";
    }

    public int Capacity => _Capacity;

    public int ApproximateDepth
    {
        get
        {
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM QueuedRuns WHERE ClaimedBy IS NULL";
            return Convert.ToInt32(cmd.ExecuteScalar());
        }
    }

    public EnqueueResult TryEnqueue(ReviewRequest request)
    {
        using var connection = Open();
        // BEGIN IMMEDIATE serializes the capacity check + insert against concurrent enqueues.
        using var transaction = connection.BeginTransaction(deferred: false);
        int unclaimed;
        using (var count = connection.CreateCommand())
        {
            count.Transaction = transaction;
            count.CommandText = "SELECT COUNT(*) FROM QueuedRuns WHERE ClaimedBy IS NULL";
            unclaimed = Convert.ToInt32(count.ExecuteScalar());
            if (unclaimed >= _Capacity)
            {
                QueueTelemetry.QueueRejected.Add(1);
                return new EnqueueResult(false, unclaimed);
            }
        }

        using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText =
            "INSERT INTO QueuedRuns (RunId, Org, Project, RepositoryId, PrId, EnqueuedAt, HeadSha, TraceParent, TraceState, Trigger, Kind, ForceReview) " +
            "VALUES ($runId, $org, $project, $repo, $prId, $enqueuedAt, $headSha, $traceParent, $traceState, $trigger, $kind, $forceReview);";
        insert.Parameters.AddWithValue("$runId", request.RunId.ToString());
        insert.Parameters.AddWithValue("$org", request.Pr.Org);
        insert.Parameters.AddWithValue("$project", request.Pr.Project);
        insert.Parameters.AddWithValue("$repo", request.Pr.RepositoryId);
        insert.Parameters.AddWithValue("$prId", request.Pr.PrId);
        insert.Parameters.AddWithValue("$enqueuedAt", Stamp(request.EnqueuedAt));
        insert.Parameters.AddWithValue("$headSha", (object?) request.HeadSha ?? DBNull.Value);
        insert.Parameters.AddWithValue("$traceParent", (object?) TraceParentOf(request.EnqueueContext) ?? DBNull.Value);
        insert.Parameters.AddWithValue("$traceState", (object?) request.EnqueueContext?.TraceState ?? DBNull.Value);
        insert.Parameters.AddWithValue("$trigger", request.Trigger.ToString());
        insert.Parameters.AddWithValue("$kind", request.Kind.ToString());
        insert.Parameters.AddWithValue("$forceReview", request.ForceReview);
        insert.ExecuteNonQuery();
        transaction.Commit();
        // No fallible IO after commit: callers must not roll back an accepted enqueue.
        return new EnqueueResult(true, unclaimed + 1);
    }

    public async IAsyncEnumerable<ClaimedReviewRequest> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var claimed = await TryClaimAsync(ct).ConfigureAwait(false);
            if (claimed is not null)
            {
                yield return claimed;
                continue;
            }

            await Task.Delay(_PollInterval, _Clock, ct).ConfigureAwait(false);
        }
    }

    public bool Acknowledge(QueueLease lease)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _Clock.GetUtcNow();
        if (lease.ExpiresAt <= now) return false;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "DELETE FROM QueuedRuns WHERE RunId = $runId AND ClaimedBy = $token AND ClaimedAt > $liveAfter";
        cmd.Parameters.AddWithValue("$runId", lease.RunId.ToString());
        cmd.Parameters.AddWithValue("$token", lease.Token.ToString("N"));
        cmd.Parameters.AddWithValue("$liveAfter", Stamp(now - _ClaimTtl));
        var acknowledged = cmd.ExecuteNonQuery() == 1;
        transaction.Commit();
        return acknowledged;
    }

    public QueueLease? RenewClaim(QueueLease lease)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _Clock.GetUtcNow();
        if (lease.ExpiresAt <= now) return null;
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText =
            "UPDATE QueuedRuns SET ClaimedAt = $now WHERE RunId = $runId AND ClaimedBy = $token AND ClaimedAt > $liveAfter;";
        cmd.Parameters.AddWithValue("$now", Stamp(now));
        cmd.Parameters.AddWithValue("$token", lease.Token.ToString("N"));
        cmd.Parameters.AddWithValue("$runId", lease.RunId.ToString());
        cmd.Parameters.AddWithValue("$liveAfter", Stamp(now - _ClaimTtl));
        if (cmd.ExecuteNonQuery() != 1) return null;
        transaction.Commit();
        return lease with { ExpiresAt = now + _ClaimTtl };
    }

    public ReviewRequest? TryGetQueued(Guid runId)
        => TryGetByRunId(runId) is { IsClaimed: false } pending ? pending.Request : null;

    public QueueRunSnapshot? TryGetByRunId(Guid runId)
    {
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText =
            "SELECT RunId, Org, Project, RepositoryId, PrId, EnqueuedAt, HeadSha, TraceParent, TraceState, Trigger, Kind, ForceReview, " +
            "ClaimedBy IS NOT NULL FROM QueuedRuns WHERE RunId = $runId";
        cmd.Parameters.AddWithValue("$runId", runId.ToString());
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new QueueRunSnapshot(ReadRequest(reader), reader.GetBoolean(12)) : null;
    }

    public async Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct)
    {
        var result = new List<QueueRunSnapshot>();
        foreach (var batch in prs.Distinct().Chunk(100))
        {
            ct.ThrowIfCancellationRequested();
            using var connection = Open();
            using var cmd = connection.CreateCommand();
            var values = new List<string>();
            for (var i = 0; i < batch.Length; i++)
            {
                var pr = batch[i];
                values.Add($"($o{i},$p{i},$r{i},$n{i})");
                cmd.Parameters.AddWithValue($"$o{i}", pr.Org);
                cmd.Parameters.AddWithValue($"$p{i}", pr.Project);
                cmd.Parameters.AddWithValue($"$r{i}", pr.RepositoryId);
                cmd.Parameters.AddWithValue($"$n{i}", pr.PrId);
            }
            cmd.CommandText = $"""
                WITH wanted(Org,Project,RepositoryId,PrId) AS (VALUES {string.Join(',', values)})
                SELECT q.RunId,q.Org,q.Project,q.RepositoryId,q.PrId,q.EnqueuedAt,q.HeadSha,
                    q.TraceParent,q.TraceState,q.Trigger,q.Kind,q.ForceReview,q.ClaimedBy IS NOT NULL
                FROM QueuedRuns q JOIN wanted w ON q.Org=w.Org AND q.Project=w.Project
                    AND q.RepositoryId=w.RepositoryId AND q.PrId=w.PrId
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                result.Add(new(ReadRequest(reader), reader.GetBoolean(12)));
        }
        return result;
    }

    public async Task<IReadOnlyList<QueueRunSnapshot>> GetPendingHistoryAsync(int count, CancellationToken ct)
    {
        if (count is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(count));
        using var connection = Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT RunId,Org,Project,RepositoryId,PrId,EnqueuedAt,HeadSha,
                TraceParent,TraceState,Trigger,Kind,ForceReview,ClaimedBy IS NOT NULL
            FROM QueuedRuns ORDER BY EnqueuedAt DESC,RunId DESC LIMIT $count
            """;
        cmd.Parameters.AddWithValue("$count", count);
        var result = new List<QueueRunSnapshot>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
            result.Add(new(ReadRequest(reader), reader.GetBoolean(12)));
        return result;
    }

    private async Task<ClaimedReviewRequest?> TryClaimAsync(CancellationToken ct)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction(deferred: false);
        var now = _Clock.GetUtcNow();
        ReviewRequest? request;
        bool reclaimed;
        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText =
                "SELECT RunId, Org, Project, RepositoryId, PrId, EnqueuedAt, HeadSha, TraceParent, TraceState, Trigger, Kind, ForceReview, " +
                "ClaimedBy IS NOT NULL FROM QueuedRuns " +
                "WHERE ClaimedBy IS NULL OR ClaimedAt <= $reclaimBefore ORDER BY rowid LIMIT 1;";
            select.Parameters.AddWithValue("$reclaimBefore", Stamp(now - _ClaimTtl));
            await using var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            request = ReadRequest(reader);
            reclaimed = reader.GetBoolean(12);
        }

        var token = Guid.NewGuid();
        using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE QueuedRuns SET ClaimedBy = $token, ClaimedAt = $now WHERE RunId = $runId AND (ClaimedBy IS NULL OR ClaimedAt <= $reclaimBefore);";
            update.Parameters.AddWithValue("$token", token.ToString("N"));
            update.Parameters.AddWithValue("$now", Stamp(now));
            update.Parameters.AddWithValue("$runId", request.RunId.ToString());
            update.Parameters.AddWithValue("$reclaimBefore", Stamp(now - _ClaimTtl));
            if (update.ExecuteNonQuery() != 1) return null;
        }

        transaction.Commit();
        if (reclaimed)
        {
            QueueTelemetry.QueueReclaimed.Add(1);
        }

        return new ClaimedReviewRequest(request,
            new QueueLease(request.RunId, token, now + _ClaimTtl));
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_ConnectionString);
        try
        {
            connection.Open();
            using var pragma = connection.CreateCommand();
            pragma.CommandText = _Pragmas;
            pragma.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            // Never leak the native handle when open/pragma fails (transient lock or
            // journal errors during startup/polling).
            connection.Dispose();
            throw;
        }
    }

    // UTC "O" stamps: lexicographic comparison in SQL equals chronological comparison.
    private static string Stamp(DateTimeOffset at)
        => at.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseStamp(string stamp)
        => DateTimeOffset.Parse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static string? TraceParentOf(ActivityContext? context)
    {
        if (context is not { } ctx || ctx.TraceId == default)
        {
            return null;
        }

        var flags = ctx.TraceFlags.HasFlag(ActivityTraceFlags.Recorded) ? "01" : "00";
        return $"00-{ctx.TraceId}-{ctx.SpanId}-{flags}";
    }

    private static ReviewRequest ReadRequest(DbDataReader reader)
    {
        ActivityContext? context = null;
        var traceParent = reader.IsDBNull(7) ? null : reader.GetString(7);
        if (traceParent is not null
            && ActivityContext.TryParse(traceParent, reader.IsDBNull(8) ? null : reader.GetString(8), isRemote: true, out var parsed))
        {
            context = parsed;
        }

        var triggerText = reader.IsDBNull(9) ? null : reader.GetString(9);
        var trigger = triggerText is not null && Enum.TryParse<EnqueueTrigger>(triggerText, out var parsedTrigger)
                                              && Enum.IsDefined(parsedTrigger)
            ? parsedTrigger
            : EnqueueTrigger.Manual;
        var kindText = reader.IsDBNull(10) ? null : reader.GetString(10);
        var kind = kindText is not null && Enum.TryParse<RunKind>(kindText, out var parsedKind)
                                        && Enum.IsDefined(parsedKind)
            ? parsedKind
            : RunKind.Review;

        return new ReviewRequest(
            Guid.Parse(reader.GetString(0)),
            new PrKey(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)),
            ParseStamp(reader.GetString(5)),
            context,
            reader.IsDBNull(6) ? null : reader.GetString(6),
            trigger,
            kind,
            reader.GetBoolean(11));
    }
}
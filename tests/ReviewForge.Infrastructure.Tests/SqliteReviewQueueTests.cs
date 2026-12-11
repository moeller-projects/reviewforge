using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SqliteReviewQueueTests : IDisposable
{
    private readonly string _DbPath = Path.Combine(Path.GetTempPath(), "rf-queue-" + Guid.NewGuid().ToString("N") + ".db");

    public void Dispose()
    {
        foreach (var suffix in new[] {string.Empty, "-wal", "-shm"})
        {
            var path = _DbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static SqliteReviewQueue NewQueue(string dbPath, int capacity = 100, TimeProvider? clock = null)
    {
        var connectionString = $"Data Source={dbPath};Pooling=False";
        new SqliteDatabaseInitializer(connectionString).InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return new(connectionString, capacity, clock);
    }

    private static ReviewRequest Request(int prId, DateTimeOffset? enqueuedAt = null)
        => new(Guid.NewGuid(), new PrKey("o", "p", "r", prId), enqueuedAt ?? DateTimeOffset.UtcNow);

    [Fact]
    public async Task Dashboard_snapshot_includes_claimed_rows_after_restart_without_changing_claims()
    {
        var queue = NewQueue(_DbPath);
        var claimed = Request(1) with { ForceReview = true, HeadSha = "head" };
        var pending = Request(2);
        queue.TryEnqueue(claimed);
        queue.TryEnqueue(pending);
        var originalClaim = await ClaimDeliveryAsync(queue);
        var restarted = NewQueue(_DbPath);
        var keys = Enumerable.Range(1, 501).Select(i => new PrKey("o", "p", "r", i)).ToArray();
        var rows = await restarted.GetPendingAsync(keys, TestContext.Current.CancellationToken);
        Assert.Equal(2, rows.Count);
        var row = Assert.Single(rows, r => r.Request.RunId == claimed.RunId);
        Assert.True(row.IsClaimed);
        Assert.True(row.Request.ForceReview);
        Assert.Equal("head", row.Request.HeadSha);
        Assert.False(Assert.Single(rows, r => r.Request.RunId == pending.RunId).IsClaimed);
        Assert.Null(restarted.TryGetQueued(claimed.RunId));
        Assert.True(restarted.TryGetByRunId(claimed.RunId)!.IsClaimed);
        Assert.False(restarted.TryGetByRunId(pending.RunId)!.IsClaimed);
        Assert.Null(restarted.TryGetByRunId(Guid.NewGuid()));
        Assert.NotNull(restarted.RenewClaim(originalClaim.Lease));
        Assert.Null(restarted.RenewClaim(originalClaim.Lease with { Token = Guid.NewGuid() }));
        Assert.Empty(await restarted.GetPendingAsync([], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Dequeue_returns_enqueues_in_fifo_order_with_full_round_trip()
    {
        var queue = NewQueue(_DbPath);
        var t0 = DateTimeOffset.UtcNow;
        Assert.True(queue.TryEnqueue(new ReviewRequest(
            Guid.NewGuid(), new PrKey("o", "p", "r", 1), t0, HeadSha: "head-1")).Accepted);
        Assert.True(queue.TryEnqueue(Request(2, t0.AddSeconds(1))).Accepted);

        var first = await ClaimOneAsync(queue);
        var second = await ClaimOneAsync(queue);

        Assert.Equal(1, first.Pr.PrId);
        Assert.Equal("head-1", first.HeadSha);
        Assert.Equal(t0, first.EnqueuedAt);
        Assert.Equal(2, second.Pr.PrId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Force_round_trips_through_status_claim_and_reclaim(bool force)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1) with { ForceReview = force };
        Assert.True(queue.TryEnqueue(request).Accepted);
        Assert.Equal(force, queue.TryGetQueued(request.RunId)!.ForceReview);
        Assert.Equal(force, (await ClaimOneAsync(queue)).ForceReview);
        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(force, (await ClaimOneAsync(NewQueue(_DbPath, clock: clock))).ForceReview);
    }

    [Fact]
    public async Task Trigger_round_trips_in_durable_queue()
    {
        var queue = NewQueue(_DbPath);
        var request = Request(1) with { Trigger = EnqueueTrigger.Discovery };
        Assert.True(queue.TryEnqueue(request).Accepted);

        var dequeued = await ClaimOneAsync(queue);

        Assert.Equal(EnqueueTrigger.Discovery, dequeued.Trigger);
    }
    [Fact]
    public async Task Resolve_kind_round_trips_and_null_kind_defaults_to_review()
    {
        var queue = NewQueue(_DbPath);
        var resolve = Request(9) with { Kind = RunKind.Resolve };
        Assert.True(queue.TryEnqueue(resolve).Accepted);

        var loaded = await ClaimOneAsync(queue);

        Assert.Equal(RunKind.Resolve, loaded.Kind);

        var legacyPath = Path.Combine(Path.GetTempPath(), "rf-queue-legacy-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            await new SqliteDatabaseInitializer($"Data Source={legacyPath};Pooling=False").InitializeAsync(TestContext.Current.CancellationToken);
            using (var connection = new SqliteConnection($"Data Source={legacyPath};Pooling=False"))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    INSERT INTO QueuedRuns
                        (RunId, Org, Project, RepositoryId, PrId, EnqueuedAt)
                    VALUES ($runId, 'o', 'p', 'r', 10, $enqueuedAt);
                    """;
                command.Parameters.AddWithValue("$runId", Guid.NewGuid().ToString());
                command.Parameters.AddWithValue("$enqueuedAt", DateTimeOffset.UtcNow.ToString("O"));
                await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            var legacy = await ClaimOneAsync(NewQueue(legacyPath));
            Assert.Equal(RunKind.Review, legacy.Kind);
            Assert.False(legacy.ForceReview);
        }
        finally
        {
            foreach (var suffix in new[] {"", "-wal", "-shm"})
            {
                if (File.Exists(legacyPath + suffix)) File.Delete(legacyPath + suffix);
            }
        }
    }

    [Fact]
    public async Task Null_trigger_reads_as_manual()
    {
        await new SqliteDatabaseInitializer($"Data Source={_DbPath};Pooling=False").InitializeAsync(TestContext.Current.CancellationToken);
        var request = Request(8);
        using (var connection = new SqliteConnection($"Data Source={_DbPath};Pooling=False"))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO QueuedRuns
                    (RunId, Org, Project, RepositoryId, PrId, EnqueuedAt, HeadSha)
                VALUES ($runId, 'o', 'p', 'r', 8, $enqueuedAt, NULL);
                """;
            command.Parameters.AddWithValue("$runId", request.RunId.ToString());
            command.Parameters.AddWithValue("$enqueuedAt", request.EnqueuedAt.UtcDateTime.ToString("O"));
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var queue = NewQueue(_DbPath);
        Assert.False(queue.TryGetQueued(request.RunId)!.ForceReview);
        var dequeued = await ClaimOneAsync(queue);

        Assert.False(dequeued.ForceReview);
        Assert.Equal(request.RunId, dequeued.RunId);
        Assert.Equal(EnqueueTrigger.Manual, dequeued.Trigger);
        using var verify = new SqliteConnection($"Data Source={_DbPath};Pooling=False");
        await verify.OpenAsync(TestContext.Current.CancellationToken);
        await using var check = verify.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('QueuedRuns') WHERE name = 'Trigger'";
        Assert.Equal(1L, Convert.ToInt64(await check.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public void Enqueue_rejects_past_capacity_with_unclaimed_depth()
    {
        var queue = NewQueue(_DbPath, capacity: 2);
        Assert.True(queue.TryEnqueue(Request(1)).Accepted);
        Assert.True(queue.TryEnqueue(Request(2)).Accepted);

        var rejected = queue.TryEnqueue(Request(3));

        Assert.False(rejected.Accepted);
        Assert.Equal(2, rejected.QueueDepth);
        Assert.Equal(2, queue.ApproximateDepth);
    }

    [Fact]
    public async Task Racing_consumers_never_double_claim_a_row()
    {
        var queue = NewQueue(_DbPath);
        const int total = 40;
        for (var i = 1; i <= total; i++)
        {
            Assert.True(queue.TryEnqueue(Request(i)).Accepted);
        }

        using var cts = new CancellationTokenSource();
        var claimed = new ConcurrentBag<Guid>();
        var consumers = Enumerable.Range(0, 8).Select(async _ =>
        {
            try
            {
                await foreach (var delivery in queue.ReadAllAsync(cts.Token))
                {
                    claimed.Add(delivery.Request.RunId);
                    Assert.True(queue.Acknowledge(delivery.Lease));
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // drained; the test canceled the enumerator
            }
        }).ToArray();

        while (claimed.Count < total)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        await cts.CancelAsync();
        await Task.WhenAll(consumers);

        Assert.Equal(total, claimed.Distinct().Count());
        Assert.Equal(0, queue.ApproximateDepth);
    }

    [Fact]
    public async Task RenewClaim_extends_only_a_live_attempt_lease()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var delivery = await ClaimDeliveryAsync(queue);
        var current = delivery.Lease;

        for (var i = 0; i < 4; i++)
        {
            clock.Advance(TimeSpan.FromMinutes(3));
            current = Assert.IsType<QueueLease>(queue.RenewClaim(current));
            Assert.Equal(delivery.Lease.Token, current.Token);
            Assert.True(current.ExpiresAt > delivery.Lease.ExpiresAt);
        }

        clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Null(await ProbeClaimableAsync(new SqliteReviewQueue(
            $"Data Source={_DbPath};Pooling=False", 100, clock, pollInterval: TimeSpan.FromMilliseconds(10))));
        Assert.Null(queue.RenewClaim(new QueueLease(Guid.NewGuid(), Guid.NewGuid(), clock.GetUtcNow().AddMinutes(10))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Expired_claim_is_reclaimed_with_new_token_and_fences_old_owner(bool separateInstance)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var first = await ClaimDeliveryAsync(queue);

        clock.Advance(TimeSpan.FromMinutes(11));

        var successor = separateInstance ? NewQueue(_DbPath, clock: clock) : queue;
        var next = await ClaimDeliveryAsync(successor);
        Assert.Equal(request.RunId, next.Request.RunId);
        Assert.NotEqual(first.Lease.Token, next.Lease.Token);
        Assert.Null(queue.RenewClaim(first.Lease));
        Assert.False(queue.Acknowledge(first.Lease));
        var staleButLive = first.Lease with { ExpiresAt = clock.GetUtcNow().AddMinutes(10) };
        Assert.Null(queue.RenewClaim(staleButLive));
        Assert.False(queue.Acknowledge(staleButLive));
        Assert.True(queue.TryGetByRunId(request.RunId)!.IsClaimed);
        var renewed = Assert.IsType<QueueLease>(successor.RenewClaim(next.Lease));
        Assert.True(successor.Acknowledge(renewed));
        Assert.Equal(0, queue.ApproximateDepth);
    }

    [Fact]
    public async Task Expired_legacy_worker_id_claim_is_reclaimed_without_a_schema_change()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        using (var connection = new SqliteConnection($"Data Source={_DbPath};Pooling=False"))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE QueuedRuns SET ClaimedBy = 'legacy-worker', ClaimedAt = $claimedAt WHERE RunId = $runId";
            update.Parameters.AddWithValue("$claimedAt", (clock.GetUtcNow() - TimeSpan.FromMinutes(11)).UtcDateTime.ToString("O"));
            update.Parameters.AddWithValue("$runId", request.RunId.ToString());
            await update.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var reclaimed = await ClaimDeliveryAsync(queue);

        Assert.Equal(request.RunId, reclaimed.Request.RunId);
        Assert.NotEqual(Guid.Empty, reclaimed.Lease.Token);
        Assert.True(queue.Acknowledge(reclaimed.Lease));
    }

    [Fact]
    public async Task Claimed_lease_deadline_starts_after_waiting_for_sqlite_write_lock()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        using var lockConnection = new SqliteConnection($"Data Source={_DbPath};Pooling=False");
        await lockConnection.OpenAsync(TestContext.Current.CancellationToken);
        using var writeLock = lockConnection.BeginTransaction(deferred: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var claim = Task.Run(async () =>
        {
            started.TrySetResult();
            return await ClaimDeliveryAsync(queue);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(claim.IsCompleted);

        clock.Advance(TimeSpan.FromMinutes(10));
        writeLock.Commit();

        var delivery = await claim.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(delivery.Lease.ExpiresAt > clock.GetUtcNow());
        Assert.True(queue.Acknowledge(delivery.Lease));
    }

    [Theory]
    [InlineData("renew")]
    [InlineData("ack")]
    public async Task Lease_operations_recheck_expiry_after_waiting_for_sqlite_write_lock(string operationName)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var delivery = await ClaimDeliveryAsync(queue);
        using var lockConnection = new SqliteConnection($"Data Source={_DbPath};Pooling=False");
        await lockConnection.OpenAsync(TestContext.Current.CancellationToken);
        using var writeLock = lockConnection.BeginTransaction(deferred: false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operation = Task.Run(() =>
        {
            started.TrySetResult();
            return operationName == "renew"
                ? queue.RenewClaim(delivery.Lease) is not null
                : queue.Acknowledge(delivery.Lease);
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken);
        Assert.False(operation.IsCompleted);

        clock.Advance(TimeSpan.FromMinutes(10));
        writeLock.Commit();

        Assert.False(await operation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.True(queue.TryGetByRunId(request.RunId)!.IsClaimed);
    }

    [Theory]
    [InlineData(-1, true, "renew")]
    [InlineData(0, false, "renew")]
    [InlineData(1, false, "renew")]
    [InlineData(-1, true, "ack")]
    [InlineData(0, false, "ack")]
    [InlineData(1, false, "ack")]
    public async Task Lease_operations_agree_at_the_expiry_boundary(int offsetTicks, bool live, string operation)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var delivery = await ClaimDeliveryAsync(queue);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(offsetTicks));

        var wrongToken = delivery.Lease with { Token = Guid.NewGuid() };
        Assert.Null(queue.RenewClaim(wrongToken));
        Assert.False(queue.Acknowledge(wrongToken));
        var succeeded = operation == "renew"
            ? queue.RenewClaim(delivery.Lease) is not null
            : queue.Acknowledge(delivery.Lease);
        Assert.Equal(live, succeeded);
        Assert.Equal(operation != "ack" || !live, queue.TryGetByRunId(request.RunId) is not null);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public async Task Reclaim_uses_the_complementary_expiry_boundary(int offsetTicks, bool reclaimable)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await ClaimDeliveryAsync(queue);
        clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(offsetTicks));

        var reclaimed = await ProbeClaimableAsync(queue);

        Assert.Equal(reclaimable, reclaimed is not null);
        if (reclaimable) Assert.Equal(request.RunId, reclaimed!.Request.RunId);
    }

    [Fact]
    public async Task Expired_lease_cannot_be_renewed_or_acknowledged_before_reclaim()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var queue = NewQueue(_DbPath, clock: clock);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var delivery = await ClaimDeliveryAsync(queue);

        clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Null(queue.RenewClaim(delivery.Lease));
        Assert.False(queue.Acknowledge(delivery.Lease));
        Assert.True(queue.TryGetByRunId(request.RunId)!.IsClaimed);
    }

    [Fact]
    public async Task Trace_context_round_trips_through_the_row()
    {
        var queue = NewQueue(_DbPath);
        var context = new ActivityContext(
            ActivityTraceId.CreateRandom(),
            ActivitySpanId.CreateRandom(),
            ActivityTraceFlags.Recorded,
            "rf=test");
        Assert.True(queue.TryEnqueue(new ReviewRequest(
            Guid.NewGuid(), new PrKey("o", "p", "r", 7), DateTimeOffset.UtcNow, context)).Accepted);

        var claimed = await ClaimOneAsync(queue);

        Assert.Equal(context.TraceId, claimed.EnqueueContext!.Value.TraceId);
        Assert.Equal(context.SpanId, claimed.EnqueueContext.Value.SpanId);
        Assert.Equal(context.TraceFlags, claimed.EnqueueContext.Value.TraceFlags);
        Assert.Equal("rf=test", claimed.EnqueueContext.Value.TraceState);
    }

    [Fact]
    public async Task Acknowledge_removes_the_row_and_queued_lookup_only_sees_unclaimed_rows()
    {
        var queue = NewQueue(_DbPath);
        var request = Request(1);
        Assert.True(queue.TryEnqueue(request).Accepted);
        Assert.Equal(request.RunId, queue.TryGetQueued(request.RunId)?.RunId);

        var claimed = await ClaimDeliveryAsync(queue);
        Assert.Null(queue.TryGetQueued(request.RunId)); // claimed rows are not "queued"

        Assert.True(queue.Acknowledge(claimed.Lease));
        Assert.Equal(0, queue.ApproximateDepth);
        Assert.Null(queue.TryGetQueued(request.RunId));
    }

    [Fact]
    public void Capacity_exposes_the_constructor_value()
    {
        var queue = NewQueue(_DbPath, capacity: 7);

        Assert.Equal(7, queue.Capacity);
    }

    [Fact]
    public void Queue_operation_throws_when_the_database_directory_does_not_exist()
    {
        var missing = Path.Combine(
            Path.GetTempPath(), "rf-missing-" + Guid.NewGuid().ToString("N"), "queue.db");

        var queue = new SqliteReviewQueue($"Data Source={missing};Pooling=False");
        Assert.Throws<SqliteException>(() => queue.TryEnqueue(Request(1)));
    }

    /// <summary>Claims exactly one row, tolerating the poll interval when the queue is empty.</summary>
    private static async Task<ReviewRequest> ClaimOneAsync(SqliteReviewQueue queue)
        => (await ClaimDeliveryAsync(queue)).Request;

    private static async Task<ClaimedReviewRequest> ClaimDeliveryAsync(SqliteReviewQueue queue)
    {
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await foreach (var delivery in queue.ReadAllAsync(cts.Token))
        {
            return delivery;
        }

        throw new InvalidOperationException("enumeration ended without a claim");
    }

    /// <summary>Claims at most one row within a short window; null when nothing is claimable.</summary>
    private static async Task<ClaimedReviewRequest?> ProbeClaimableAsync(SqliteReviewQueue queue)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var request in queue.ReadAllAsync(cts.Token))
            {
                return request;
            }

            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}

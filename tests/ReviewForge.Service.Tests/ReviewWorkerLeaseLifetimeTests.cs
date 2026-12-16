using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using System.Runtime.CompilerServices;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public partial class ReviewWorkerTests
{
    // Single-use gates expose lifecycle cancellation through the real worker, not a synthetic publish guard.
    private sealed class LifecycleGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task WaitAsync(CancellationToken ct)
        {
            Entered.TrySetResult();
            try { await Release.Task.WaitAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled.TrySetResult();
                throw;
            }
        }
    }

    private sealed class LifecycleGateStore(string point) : FakeFindingStore, IRunExecutionStore
    {
        public LifecycleGate Gate { get; } = new();
        public bool FailAfterCommit { get; init; }
        async Task<bool> IRunExecutionStore.IsExecutionFinalizedAsync(Guid id, CancellationToken ct)
        {
            if (point == "marker") await Gate.WaitAsync(ct);
            return await base.IsExecutionFinalizedAsync(id, ct);
        }
        public override async Task SaveRunAsync(ReviewRun run, CancellationToken ct)
        {
            if (point == "failure" && !run.Success && run.CompletedAt is not null) await Gate.WaitAsync(ct);
            await base.SaveRunAsync(run, ct);
        }
        public override async Task<ReviewRun?> GetRunAsync(Guid id, CancellationToken ct)
        {
            if (point == "run") await Gate.WaitAsync(ct);
            return await base.GetRunAsync(id, ct);
        }
        async Task IRunExecutionStore.FinalizeExecutionAsync(Guid id, DateTimeOffset at, CancellationToken ct)
        {
            if (point == "finalize") await Gate.WaitAsync(ct);
            await base.FinalizeExecutionAsync(id, at, ct);
            if (point == "after-finalize") await Gate.WaitAsync(ct);
            if (FailAfterCommit) throw new IOException("finalization failed after commit");
        }
    }

    private sealed class ObservedLease(bool throws = false, Action? onDispose = null) : IDisposable
    {
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            onDispose?.Invoke();
            Disposed.TrySetResult();
            if (throws) throw new IOException("checkout disposal failed");
        }
    }

    private sealed class LifecycleStage(Func<ReviewContext, CancellationToken, Task> execute) : IReviewStage
    {
        public string Name => "lifecycle";
        public Task ExecuteAsync(ReviewContext ctx, CancellationToken ct) => execute(ctx, ct);
    }

    // Signals the worker's next MoveNext, after the yielded delivery has completed its finally.
    private sealed class ObservedDeliveryQueue(IReviewQueue inner) : IReviewQueue
    {
        public TaskCompletionSource Processed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LifecycleGate? AcknowledgementGate { get; init; }
        public int Capacity => inner.Capacity;
        public int ApproximateDepth => inner.ApproximateDepth;
        public EnqueueResult TryEnqueue(ReviewRequest request) => inner.TryEnqueue(request);
        public QueueLease? RenewClaim(QueueLease lease) => inner.RenewClaim(lease);
        public bool Acknowledge(QueueLease lease)
        {
            AcknowledgementGate?.WaitAsync(CancellationToken.None).GetAwaiter().GetResult();
            return inner.Acknowledge(lease);
        }
        public ReviewRequest? TryGetQueued(Guid id) => inner.TryGetQueued(id);
        public QueueRunSnapshot? TryGetByRunId(Guid id) => inner.TryGetByRunId(id);
        public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct)
            => inner.GetPendingAsync(prs, ct);
        public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingHistoryAsync(int count, CancellationToken ct)
            => inner.GetPendingHistoryAsync(count, ct);
        public async IAsyncEnumerable<ClaimedReviewRequest> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var delivery in inner.ReadAllAsync(ct))
            {
                yield return delivery;
                Processed.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task Reclaimed_same_run_waits_for_old_execution_and_later_recovers_without_reexecution()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "rf-attempt-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connection = $"Data Source={Path.Combine(directory, "queue.db")};Pooling=False";
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var inner = new SqliteReviewQueue(connection, clock: clock);
            var firstQueue = new ObservedDeliveryQueue(inner);
            var secondQueue = new ObservedDeliveryQueue(inner);
            var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
            Assert.True(inner.TryEnqueue(request).Accepted);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var executions = 0;
            var stage = new LifecycleStage(async (_, _) =>
            {
                Interlocked.Increment(ref executions);
                entered.TrySetResult();
                await release.Task; // a retiring operation may ignore cancellation
            });
            var builder = new TestPipelineBuilder([stage]);
            var claims = new InFlightClaims();
            Assert.True(claims.TryClaim(Key, request.RunId, out _));
            var store = new FakeFindingStore();
            using var first = new ReviewWorker(firstQueue, Options.Create(new HostOptions { WorkerCount = 1 }),
                new RunTracker(), builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
            using var second = new ReviewWorker(secondQueue, Options.Create(new HostOptions { WorkerCount = 1 }),
                new RunTracker(), builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
            await first.StartAsync(ct);
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                clock.Advance(TimeSpan.FromMinutes(11));
                await second.StartAsync(ct);
                await secondQueue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Equal(1, Volatile.Read(ref executions));
                Assert.True(claims.IsHeldBy(Key, request.RunId));
                Assert.NotNull(inner.TryGetByRunId(request.RunId)); // B must not consume the recoverable request
                await second.StopAsync(CancellationToken.None);
                release.TrySetResult();
                await firstQueue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.False(claims.IsClaimed(Key));
                Assert.NotNull(inner.TryGetByRunId(request.RunId)); // A's stale finally must not ack B
                await first.StopAsync(CancellationToken.None);

                clock.Advance(TimeSpan.FromMinutes(11));
                var recoveryQueue = new ObservedDeliveryQueue(inner);
                using var recovery = new ReviewWorker(recoveryQueue, Options.Create(new HostOptions { WorkerCount = 1 }),
                    new RunTracker(), builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
                await recovery.StartAsync(ct);
                try
                {
                    await recoveryQueue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                    Assert.Null(inner.TryGetByRunId(request.RunId));
                    Assert.Equal(1, Volatile.Read(ref executions));
                }
                finally { await recovery.StopAsync(CancellationToken.None); }
            }
            finally
            {
                release.TrySetResult();
                await first.StopAsync(CancellationToken.None);
                await second.StopAsync(CancellationToken.None);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("healthy")]
    [InlineData("lost")]
    public async Task Failure_persistence_retains_pr_ownership_and_independent_cancellation_while_lease_is_monitored(string renewal)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var store = new LifecycleGateStore("failure");
        var inner = new FailingLeaseQueue(new InMemoryReviewQueue(), clock, TimeSpan.FromSeconds(3), renewal);
        var queue = new ObservedDeliveryQueue(inner);
        var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
        Assert.True(queue.TryEnqueue(request).Accepted);
        var claims = new InFlightClaims();
        CancellationToken executionToken = default;
        var stage = new LifecycleStage((_, token) =>
        {
            executionToken = token;
            throw new IOException("pipeline failed");
        });
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), new RunTracker(),
            new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            await store.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            await inner.RenewAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            if (renewal == "lost")
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    Task.Delay(Timeout.InfiniteTimeSpan, executionToken).WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.False(store.Gate.Cancelled.Task.IsCompleted);
            Assert.True(claims.IsHeldBy(Key, request.RunId));
            store.Gate.Release.TrySetResult();
            await queue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(claims.IsClaimed(Key));
            Assert.False(Assert.Single(store.Runs).Success);
            Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
            Assert.Equal(renewal == "healthy" ? 1 : 0, inner.AcknowledgeCalls);
        }
        finally
        {
            store.Gate.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Blocked_acknowledgement_cannot_delete_a_reclaimed_successor()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "rf-ack-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connection = $"Data Source={Path.Combine(directory, "queue.db")};Pooling=False";
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var inner = new SqliteReviewQueue(connection, clock: clock);
            var gate = new LifecycleGate();
            var queue = new ObservedDeliveryQueue(inner) { AcknowledgementGate = gate };
            var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
            Assert.True(queue.TryEnqueue(request).Accepted);
            var claims = new InFlightClaims();
            var store = new FakeFindingStore();
            var stage = new LifecycleStage((ctx, _) => { ctx.Terminate("test gate skip"); return Task.CompletedTask; });
            using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), new RunTracker(),
                new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance, clock);
            await worker.StartAsync(ct);
            try
            {
                await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(claims.IsHeldBy(Key, request.RunId));
                clock.Advance(TimeSpan.FromMinutes(11));
                await using var deliveries = inner.ReadAllAsync(ct).GetAsyncEnumerator(ct);
                Assert.True(await deliveries.MoveNextAsync());
                var successor = deliveries.Current;
                gate.Release.TrySetResult();
                await queue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.NotNull(inner.TryGetByRunId(request.RunId));
                Assert.False(claims.IsClaimed(Key));
                Assert.True(inner.Acknowledge(successor.Lease));
                Assert.Empty(store.Runs);
            }
            finally
            {
                gate.Release.TrySetResult();
                await worker.StopAsync(CancellationToken.None);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("marker", "lost")]
    [InlineData("marker", "exception")]
    [InlineData("run", "lost")]
    [InlineData("run", "exception")]
    public async Task Lease_loss_cancels_preflight_without_acknowledging_or_replacing_durable_records(string point, string failure)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
        var store = new LifecycleGateStore(point);
        var run = new ReviewRun(request.RunId, Key, "head", ReviewKind.Full, clock.GetUtcNow(), clock.GetUtcNow(), true, []);
        await store.SaveRunAsync(run, ct);
        await store.FinalizeExecutionAsync(request.RunId, clock.GetUtcNow(), ct); // seed without the gate
        var queue = new FailingLeaseQueue(new InMemoryReviewQueue(), clock, TimeSpan.FromSeconds(3), failure);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var builder = new TestPipelineBuilder([new LifecycleStage((_, _) => throw new Xunit.Sdk.XunitException("preflight must not execute"))]);
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), new RunTracker(),
            builder, new InFlightClaims(), store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            await store.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            await store.Gate.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(0, queue.AcknowledgeCalls);
            Assert.Equal(run, Assert.Single(store.Runs));
            Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
        }
        finally
        {
            store.Gate.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Finalized_outcome_is_authoritative_when_lease_loss_races_marker_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
        var store = new LifecycleGateStore("finalize");
        var queue = new FailingLeaseQueue(new InMemoryReviewQueue(), clock, TimeSpan.FromSeconds(3), "lost");
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        var lease = new ObservedLease();
        CancellationToken executionToken = default;
        var stage = new LifecycleStage(async (ctx, token) =>
        {
            executionToken = token;
            ctx.RepoLease = lease;
            await store.SaveRunAsync(new ReviewRun(ctx.RunId, Key, "head", ReviewKind.Full,
                ctx.StartedAt, clock.GetUtcNow(), true, []), token);
        });
        Assert.True(queue.TryEnqueue(request).Accepted);
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            await store.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            clock.Advance(TimeSpan.FromSeconds(1));
            await queue.RenewAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, executionToken).WaitAsync(TimeSpan.FromSeconds(5), ct));
            store.Gate.Release.TrySetResult();
            await lease.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.Equal(RunState.Completed, tracker.Get(request.RunId)!.State);
            Assert.True(Assert.Single(store.Runs).Success);
            Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
            Assert.Equal(0, queue.AcknowledgeCalls);
        }
        finally
        {
            store.Gate.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
        Assert.False(claims.IsClaimed(Key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reclaimed_finalized_result_cannot_be_overwritten_by_stale_finalizer(bool throwAfterCommit)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Path.Combine(Path.GetTempPath(), "rf-finalize-race-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connection = $"Data Source={Path.Combine(directory, "queue.db")};Pooling=False";
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            var inner = new SqliteReviewQueue(connection, clock: clock);
            var firstQueue = new ObservedDeliveryQueue(inner);
            var recoveryQueue = new ObservedDeliveryQueue(inner);
            var store = new LifecycleGateStore("after-finalize") { FailAfterCommit = throwAfterCommit };
            var claims = new InFlightClaims();
            var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
            var stage = new LifecycleStage((ctx, token) => store.SaveRunAsync(new ReviewRun(
                ctx.RunId, Key, "head", ReviewKind.Full, ctx.StartedAt, clock.GetUtcNow(), true, []), token));
            Assert.True(inner.TryEnqueue(request).Accepted);
            var firstTracker = new RunTracker();
            var recoveryTracker = new RunTracker();
            using var first = new ReviewWorker(firstQueue, Options.Create(new HostOptions { WorkerCount = 1 }),
                firstTracker, new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance, clock);
            using var recovery = new ReviewWorker(recoveryQueue, Options.Create(new HostOptions { WorkerCount = 1 }),
                recoveryTracker, new TestPipelineBuilder([new LifecycleStage((_, _) => throw new Xunit.Sdk.XunitException("must not reexecute"))]),
                claims, store, NullLogger<ReviewWorker>.Instance, clock);
            await first.StartAsync(ct);
            try
            {
                await store.Gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); // marker is already committed
                Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
                clock.Advance(TimeSpan.FromMinutes(11));
                await recovery.StartAsync(ct);
                await recoveryQueue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.Null(inner.TryGetByRunId(request.RunId));
                Assert.Equal(RunState.Completed, recoveryTracker.Get(request.RunId)!.State);
                store.Gate.Release.TrySetResult();
                await firstQueue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                Assert.True(Assert.Single(store.Runs).Success);
                Assert.Equal(RunState.Completed, firstTracker.Get(request.RunId)!.State);
                Assert.False(claims.IsClaimed(Key));
            }
            finally
            {
                store.Gate.Release.TrySetResult();
                await first.StopAsync(CancellationToken.None);
                await recovery.StopAsync(CancellationToken.None);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public async Task Completing_one_consumer_attempt_does_not_cancel_or_release_another()
    {
        var ct = TestContext.Current.CancellationToken;
        var queue = new ObservedDeliveryQueue(new InMemoryReviewQueue());
        var claims = new InFlightClaims();
        var store = new FakeFindingStore();
        var first = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        var second = new ReviewRequest(Guid.NewGuid(), Key with { PrId = 2 }, DateTimeOffset.UtcNow);
        var firstEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondLease = new ObservedLease();
        ReviewContext? secondContext = null;
        CancellationToken secondToken = default;
        var stage = new LifecycleStage(async (ctx, token) =>
        {
            if (ctx.RunId == first.RunId)
            {
                firstEntered.TrySetResult();
                await releaseFirst.Task.WaitAsync(token);
            }
            else
            {
                secondContext = ctx;
                ctx.RepoLease = secondLease;
                secondToken = token;
                secondEntered.TrySetResult();
                await releaseSecond.Task.WaitAsync(token);
            }
            ctx.Terminate("test gate skip");
        });
        Assert.True(queue.TryEnqueue(first).Accepted);
        Assert.True(queue.TryEnqueue(second).Accepted);
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 2 }), new RunTracker(),
            new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance);
        await worker.StartAsync(ct);
        try
        {
            await Task.WhenAll(firstEntered.Task, secondEntered.Task).WaitAsync(TimeSpan.FromSeconds(5), ct);
            releaseFirst.TrySetResult();
            await queue.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            Assert.False(claims.IsClaimed(first.Pr));
            Assert.True(claims.IsHeldBy(second.Pr, second.RunId));
            Assert.False(secondToken.IsCancellationRequested);
            Assert.NotNull(secondContext);
            Assert.False(secondContext.Terminated);
            Assert.True(secondContext.PublishGuard!());
            Assert.False(secondLease.Disposed.Task.IsCompleted);
            Assert.Empty(store.Runs);
            releaseSecond.TrySetResult();
            await secondLease.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
        Assert.False(claims.IsClaimed(second.Pr));
        Assert.Empty(store.Runs);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Cleanup_releases_exact_pr_owner_even_when_acknowledgement_or_disposal_throws(bool ackThrows, bool disposeThrows)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var request = new ReviewRequest(Guid.NewGuid(), Key, clock.GetUtcNow());
        var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(Key, request.RunId, out _));
        var queue = new FailingLeaseQueue(new InMemoryReviewQueue(), clock, TimeSpan.FromMinutes(10), "healthy")
        { ThrowOnAcknowledge = ackThrows };
        var lease = new ObservedLease(disposeThrows, () =>
        {
            Assert.Equal(1, queue.AcknowledgeCalls); // acknowledgement precedes checkout disposal, even when it throws
            Assert.True(claims.IsHeldBy(Key, request.RunId)); // release must follow disposal
        });
        Assert.True(queue.TryEnqueue(request).Accepted);
        var stage = new LifecycleStage((ctx, _) =>
        {
            ctx.RepoLease = lease;
            ctx.Terminate("test gate skip");
            return Task.CompletedTask;
        });
        var store = new FakeFindingStore();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), new RunTracker(),
            new TestPipelineBuilder([stage]), claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            await Assert.ThrowsAsync<IOException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.True(lease.Disposed.Task.IsCompleted);
            Assert.False(claims.IsClaimed(Key));
            Assert.Empty(store.Runs); // cleanup failures must not persist skipped runs
            var successor = Guid.NewGuid();
            Assert.True(claims.TryClaim(Key, successor, out _));
            claims.Release(Key, request.RunId);
            Assert.True(claims.IsHeldBy(Key, successor));
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }
}

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ExecutionReclaimTests
{
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public async Task Finalized_execution_is_acknowledged_without_profile(bool sqlite, bool success, bool competingClaim)
    {
        var path = Path.Combine(Path.GetTempPath(), $"execution-reclaim-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            var clock = new FakeTimeProvider();
            var key = new PrKey("o", "p", "r", 1);
            var request = new ReviewRequest(Guid.NewGuid(), key, clock.GetUtcNow());
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var originalQueue = new SqliteReviewQueue(connection, clock: clock);
            Assert.True(originalQueue.TryEnqueue(request).Accepted);
            await using (var pending = originalQueue.ReadAllAsync(ct).GetAsyncEnumerator(ct))
                Assert.True(await pending.MoveNextAsync());
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var run = new ReviewRun(request.RunId, key, "head", ReviewKind.Full,
                clock.GetUtcNow(), clock.GetUtcNow(), success, []);
            await store.SaveRunAsync(run, ct);
            await ((IRunExecutionStore)store).FinalizeExecutionAsync(request.RunId, clock.GetUtcNow(), ct);
            if (store is FakeFindingStore fake) fake.ThrowOnModelProfileRead = true;
            clock.Advance(TimeSpan.FromMinutes(11));
            if (sqlite) store = new SqliteFindingStore(connection);
            var queue = new SqliteReviewQueue(connection, clock: clock);
            var tracker = new RunTracker();
            var claims = new InFlightClaims();
            var holder = competingClaim ? Guid.NewGuid() : request.RunId;
            Assert.True(claims.TryClaim(key, holder, out _));
            var builder = new UnexpectedBuilder();
            using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
                tracker, builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
            await worker.StartAsync(ct);
            try
            {
                for (var i = 0; i < 200 && (await queue.GetPendingAsync([key], ct)).Count > 0; i++)
                    await Task.Delay(10, ct);
                Assert.Empty(await queue.GetPendingAsync([key], ct));
                Assert.Equal(success ? RunState.Completed : RunState.Failed, tracker.Get(request.RunId)!.State);
                Assert.Equal(0, builder.BuildCalls);
                Assert.Equal(System.Text.Json.JsonSerializer.Serialize(run),
                    System.Text.Json.JsonSerializer.Serialize(await store.GetRunAsync(request.RunId, ct)));
            }
            finally { await worker.StopAsync(ct); }
            // Queue acknowledgement precedes finally cleanup; StopAsync is the release barrier.
            Assert.False(claims.IsHeldBy(key, request.RunId));
            Assert.Equal(competingClaim, claims.IsHeldBy(key, holder));
        }
        finally
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Marker_without_terminal_run_does_not_acknowledge_or_execute(bool shellExists)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var key = new PrKey("o", "p", "r", 1);
        var request = new ReviewRequest(Guid.NewGuid(), key, clock.GetUtcNow());
        var store = new FakeFindingStore();
        if (shellExists)
            await store.SaveRunAsync(new ReviewRun(request.RunId, key, "head", ReviewKind.Full,
                clock.GetUtcNow(), null, false, []), ct);
        await store.FinalizeExecutionAsync(request.RunId, clock.GetUtcNow(), ct);
        var queue = new InMemoryReviewQueue();
        Assert.True(queue.TryEnqueue(request).Accepted);
        var builder = new UnexpectedBuilder();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
            new RunTracker(), builder, new InFlightClaims(), store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(5), ct));
            Assert.Equal(0, builder.BuildCalls);
            Assert.Equal(shellExists ? 1 : 0, store.Runs.Count);
        }
        finally { await worker.StopAsync(ct); }
    }

    private sealed class UnexpectedBuilder : IPipelineBuilder
    {
        public int BuildCalls { get; private set; }
        public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
        {
            BuildCalls++;
            throw new InvalidOperationException("A finalized execution must not execute again.");
        }
    }
}

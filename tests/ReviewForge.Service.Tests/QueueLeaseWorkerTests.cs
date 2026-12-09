using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public class QueueLeaseWorkerTests
{
    private static readonly PrKey Key = new("o", "p", "r", 1);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Lease_failure_cancels_blocked_execution_and_fences_publication_before_completion(bool throws, bool terminated)
    {
        var clock = new FakeTimeProvider();
        var queue = new InMemoryReviewQueue { OnRenewClaim = _ => false };
        if (throws) queue.ThrowOnRenewClaim = new InvalidOperationException("lease storage failed");
        var builder = new BlockedBuilder { TerminateOnFinish = terminated };
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        var store = new FakeFindingStore();
        var acked = Signal();
        queue.OnAcknowledge = _ => acked.TrySetResult();
        var id = Guid.NewGuid();
        claims.TryClaim(Key, id, out _);
        queue.TryEnqueue(new ReviewRequest(id, Key, clock.GetUtcNow()));
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
            tracker, builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await builder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromMinutes(3));
            await builder.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(builder.Context!.PublishGuard!());
            Assert.True(claims.IsHeldBy(Key, id)); // Do not release while cancellation-ignoring work still runs.
            Assert.False(acked.Task.IsCompleted);
            builder.Finish.TrySetResult();
            await acked.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await worker.StopAsync(TestContext.Current.CancellationToken);
            Assert.Equal(RunState.Failed, tracker.Get(id)!.State);
            Assert.Equal("internal error — see run log", tracker.Get(id)!.Detail);
            if (terminated)
                Assert.Empty(store.Runs);
            else
                Assert.False(Assert.Single(store.Runs).Success);
            Assert.Equal(!terminated, await store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
            Assert.False(claims.IsClaimed(Key));
            Assert.False(builder.PublicationAllowed);
        }
        finally
        {
            builder.Finish.TrySetResult();
            await worker.StopAsync(TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task Normal_lease_renews_and_host_shutdown_is_not_a_renewal_failure()
    {
        var clock = new FakeTimeProvider();
        var renewed = Signal();
        var queue = new InMemoryReviewQueue { OnRenewClaim = _ => { renewed.TrySetResult(); return true; } };
        var builder = new BlockedBuilder { ObserveCancellation = true };
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        var store = new FakeFindingStore();
        var id = Guid.NewGuid();
        queue.TryEnqueue(new ReviewRequest(id, Key, clock.GetUtcNow()));
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
            tracker, builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await builder.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.Advance(TimeSpan.FromMinutes(3));
        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.True(builder.Context!.PublishGuard!());
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Failed, tracker.Get(id)!.State);
        Assert.Equal("cancelled by host shutdown", tracker.Get(id)!.Detail);
        Assert.False(claims.IsClaimed(Key));
        Assert.True(await store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Acknowledgement_failure_still_releases_reservation_and_preserves_execution_marker()
    {
        var queue = new InMemoryReviewQueue { OnAcknowledge = _ => throw new InvalidOperationException("ack failed") };
        var builder = new BlockedBuilder();
        builder.Finish.SetResult();
        var claims = new InFlightClaims();
        var store = new FakeFindingStore();
        var id = Guid.NewGuid();
        claims.TryClaim(Key, id, out _);
        queue.TryEnqueue(new ReviewRequest(id, Key, DateTimeOffset.UtcNow));
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
            new RunTracker(), builder, claims, store, NullLogger<ReviewWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal("ack failed", error.Message);
        Assert.False(claims.IsClaimed(Key));
        Assert.True(await store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
    }

    // Single-use stage deliberately ignores cancellation until released, proving the guard independently.
    private sealed class BlockedBuilder : IPipelineBuilder, IReviewStage
    {
        public string Name => "blocked";
        public bool ObserveCancellation { get; init; }
        public bool TerminateOnFinish { get; init; }
        public TaskCompletionSource Entered { get; } = Signal();
        public TaskCompletionSource Cancelled { get; } = Signal();
        public TaskCompletionSource Finish { get; } = Signal();
        public ReviewContext? Context { get; private set; }
        public bool PublicationAllowed { get; private set; }
        public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
            => new([this], NullLogger<ReviewPipeline>.Instance);
        public async Task ExecuteAsync(ReviewContext context, CancellationToken ct)
        {
            Context = context;
            using var registration = ct.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            if (ObserveCancellation) await Finish.Task.WaitAsync(ct);
            else await Finish.Task;
            PublicationAllowed = context.PublishGuard!();
            if (TerminateOnFinish) context.Terminate("stale skip after lease loss");
        }
    }
}

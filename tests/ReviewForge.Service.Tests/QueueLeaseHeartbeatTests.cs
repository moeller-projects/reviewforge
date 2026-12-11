using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Ports;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class QueueLeaseHeartbeatTests
{
    [Fact]
    public async Task Renews_and_retains_the_latest_committed_lease()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var initial = new QueueLease(Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(10));
        using var runCancellation = new CancellationTokenSource();
        var renewed = new TaskCompletionSource<QueueLease>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var heartbeat = new QueueLeaseHeartbeat(lease =>
        {
            var next = lease with { ExpiresAt = clock.GetUtcNow().AddMinutes(10) };
            renewed.TrySetResult(next);
            stop.Cancel();
            return next;
        }, initial, runCancellation, clock);
        var task = heartbeat.RunUntilCancelled(stop.Token);

        clock.Advance(TimeSpan.FromMinutes(3));
        var committed = await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken); // response installed, not just prepared

        Assert.Equal(initial.Token, committed.Token);
        Assert.Equal(committed, heartbeat.CurrentLease);
        Assert.True(heartbeat.IsValid);
        Assert.False(runCancellation.IsCancellationRequested);
        stop.Cancel();
        await task;
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("exception")]
    [InlineData("wrong-token")]
    [InlineData("expired-response")]
    public async Task Failed_renewal_cancels_execution_and_is_reported(string failure)
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var initial = new QueueLease(Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(10));
        using var runCancellation = new CancellationTokenSource();
        var heartbeat = new QueueLeaseHeartbeat(lease => failure switch
        {
            "lost" => null,
            "exception" => throw new IOException("database unavailable"),
            "expired-response" => lease with { ExpiresAt = clock.GetUtcNow() },
            _ => lease with { Token = Guid.NewGuid(), ExpiresAt = clock.GetUtcNow().AddMinutes(10) },
        }, initial, runCancellation, clock);
        using var stop = new CancellationTokenSource();
        var task = heartbeat.RunUntilCancelled(stop.Token);

        clock.Advance(TimeSpan.FromMinutes(3));
        await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.True(runCancellation.IsCancellationRequested);
        Assert.False(heartbeat.IsValid);
        var error = Assert.Throws<InvalidOperationException>(heartbeat.ThrowIfLost);
        if (failure == "exception") Assert.IsType<IOException>(error.InnerException?.InnerException);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delayed_successful_renewal_cannot_bridge_an_unconfirmed_deadline(bool observeWhileBlocked)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var initial = new QueueLease(Guid.NewGuid(), Guid.NewGuid(), clock.GetUtcNow().AddMinutes(10));
        using var runCancellation = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        QueueLeaseHeartbeat? heartbeat = null;
        heartbeat = new QueueLeaseHeartbeat(lease =>
        {
            clock.Advance(TimeSpan.FromMinutes(8)); // renewal began at minute 3; old confirmation expires at 10
            if (observeWhileBlocked) Assert.False(heartbeat!.IsValid);
            stop.Cancel();
            return lease with { ExpiresAt = clock.GetUtcNow().AddMinutes(10) };
        }, initial, runCancellation, clock);
        var task = heartbeat.RunUntilCancelled(stop.Token);

        clock.Advance(TimeSpan.FromMinutes(3));
        try
        {
            await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(heartbeat.IsValid);
            Assert.True(runCancellation.IsCancellationRequested);
            Assert.Equal(initial, heartbeat.CurrentLease);
            Assert.Throws<InvalidOperationException>(heartbeat.ThrowIfLost);
        }
        finally
        {
            stop.Cancel();
            await task;
        }
    }

    [Fact]
    public async Task Expiry_cancels_execution_while_renewal_is_still_blocked()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var initial = new QueueLease(Guid.NewGuid(), Guid.NewGuid(), clock.GetUtcNow().AddMinutes(10));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var runCancellation = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var heartbeat = new QueueLeaseHeartbeat(lease =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return lease with { ExpiresAt = clock.GetUtcNow().AddMinutes(10) };
        }, initial, runCancellation, clock);
        var task = heartbeat.RunUntilCancelled(stop.Token);
        var advance = Task.Run(() => clock.Advance(TimeSpan.FromMinutes(3)), TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromMinutes(7));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, runCancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(heartbeat.IsValid); // no guard read or renewal response was needed to cancel
        }
        finally
        {
            release.TrySetResult();
            stop.Cancel();
            await advance;
            await task;
        }
    }

    [Fact]
    public void Expiry_invalidates_guard_without_waiting_for_the_next_heartbeat_tick()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var initial = new QueueLease(Guid.NewGuid(), Guid.NewGuid(), now.AddMinutes(10));
        using var runCancellation = new CancellationTokenSource();
        var heartbeat = new QueueLeaseHeartbeat(_ => throw new Xunit.Sdk.XunitException("must not renew an already expired lease"),
            initial, runCancellation, clock);

        clock.Advance(TimeSpan.FromMinutes(10));

        Assert.False(heartbeat.IsValid);
        Assert.True(runCancellation.IsCancellationRequested);
        Assert.Throws<InvalidOperationException>(heartbeat.ThrowIfLost);
    }
}

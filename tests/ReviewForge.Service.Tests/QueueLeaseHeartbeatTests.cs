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
        var heartbeat = new QueueLeaseHeartbeat(lease =>
        {
            var next = lease with { ExpiresAt = clock.GetUtcNow().AddMinutes(10) };
            renewed.TrySetResult(next);
            return next;
        }, initial, runCancellation, clock);
        using var stop = new CancellationTokenSource();
        var task = heartbeat.RunUntilCancelled(stop.Token);

        clock.Advance(TimeSpan.FromMinutes(3));
        var committed = await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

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

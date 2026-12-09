using Microsoft.Extensions.Time.Testing;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public class QueueLeaseHeartbeatTests
{
    [Theory]
    [InlineData("false")]
    [InlineData("throw")]
    [InlineData("cancel")]
    public async Task Rejected_or_throwing_renewal_marks_lost_before_fault_and_never_resets(string failure)
    {
        var time = new FakeTimeProvider();
        Exception error = failure == "cancel" ? new OperationCanceledException("storage cancelled") : new InvalidOperationException("storage failed");
        var queue = new InMemoryReviewQueue { OnRenewClaim = _ => false, ThrowOnRenewClaim = failure == "false" ? null : error };
        var lease = new QueueLeaseHeartbeat(queue, Guid.NewGuid(), TimeSpan.FromMinutes(3), time);
        var task = lease.RunUntilCancelled(TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMinutes(3));
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => task);
        if (failure != "false") Assert.Same(error, thrown);
        Assert.True(lease.Lost);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await lease.RunUntilCancelled(stop.Token);
        Assert.True(lease.Lost);
    }

    [Fact]
    public async Task Stop_is_not_loss_and_no_renewal_occurs_after_stop()
    {
        var time = new FakeTimeProvider();
        var calls = 0;
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new InMemoryReviewQueue { OnRenewClaim = _ => { Interlocked.Increment(ref calls); renewed.TrySetResult(); return true; } };
        var lease = new QueueLeaseHeartbeat(queue, Guid.NewGuid(), TimeSpan.FromMinutes(3), time);
        using var stop = new CancellationTokenSource();
        var task = lease.RunUntilCancelled(stop.Token);
        time.Advance(TimeSpan.FromMinutes(3));
        await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        stop.Cancel();
        await task;
        time.Advance(TimeSpan.FromDays(1));
        Assert.Equal(1, calls);
        Assert.False(lease.Lost);
    }
}

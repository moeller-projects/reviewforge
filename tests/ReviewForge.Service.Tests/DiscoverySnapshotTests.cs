using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DiscoverySnapshotTests
{
    [Fact]
    public async Task Only_completed_sweeps_replace_snapshot_and_restart_has_no_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var service = DiscoveryTestFactory.Create(source, store, new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(),
            new DiscoveryOptions(), new RetentionOptions(), clock: clock);
        Assert.Null(service.LatestCompletedSweep);

        var first = await service.RunSweepAsync(ct);
        var snapshot = Assert.IsType<CompletedDiscoverySweep>(service.LatestCompletedSweep);
        Assert.Same(first, snapshot.Report);
        Assert.Equal(clock.GetUtcNow(), snapshot.CompletedAt);
        source.ThrowOnGetOpenPullRequests = new IOException("private failure detail");
        await Assert.ThrowsAsync<IOException>(() => service.RunSweepAsync(ct));
        Assert.Same(snapshot, service.LatestCompletedSweep);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSweepAsync(cancelled.Token));
        Assert.Same(snapshot, service.LatestCompletedSweep);

        source.ThrowOnGetOpenPullRequests = null;
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await service.RunSweepAsync(ct);
        Assert.Same(second, service.LatestCompletedSweep!.Report);
        Assert.Equal(clock.GetUtcNow(), service.LatestCompletedSweep.CompletedAt);
        Assert.NotSame(snapshot, service.LatestCompletedSweep);
        var restarted = DiscoveryTestFactory.Create(source, store, new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(),
            new DiscoveryOptions(), new RetentionOptions());
        Assert.Null(restarted.LatestCompletedSweep);
    }

}

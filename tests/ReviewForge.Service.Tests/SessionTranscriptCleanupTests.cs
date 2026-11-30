using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Transcripts;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class SessionTranscriptCleanupTests
{
    [Fact]
    public async Task Cleanup_drains_multiple_bounded_batches_at_startup_and_runs_again_on_schedule()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var store = new FakeFindingStore();
        foreach (var id in Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()))
            await store.FinalizeTranscriptAsync(new RunTranscriptCollector(id, new()).Snapshot(now.AddDays(-8), now.AddDays(-1)), TestContext.Current.CancellationToken);
        using var service = new SessionTranscriptCleanupService(store, Options.Create(new SessionTranscriptOptions
            { CleanupBatchSize = 1, CleanupIntervalMinutes = 1 }), clock);
        await service.StartAsync(TestContext.Current.CancellationToken);
        await store.TranscriptCleanupObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        for (var i = 0; i < 100 && store.TranscriptCleanupCalls < 4; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        Assert.Equal(4, store.TranscriptCleanupCalls);
        Assert.Equal(3, store.Transcripts.Values.Count(s => s.State == "expired"));

        var next = Guid.NewGuid();
        await store.FinalizeTranscriptAsync(new RunTranscriptCollector(next, new()).Snapshot(now.AddDays(-8), now.AddDays(-1)), TestContext.Current.CancellationToken);
        store.TranscriptCleanupObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await store.TranscriptCleanupObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(4, store.Transcripts.Values.Count(s => s.State == "expired"));
        await service.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Cleanup_store_failure_faults_hosted_task_instead_of_being_swallowed()
    {
        var store = new FakeFindingStore { ThrowOnTranscriptCleanup = true };
        using var service = new SessionTranscriptCleanupService(store, Options.Create(new SessionTranscriptOptions()), TimeProvider.System);
        await service.StartAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExecuteTask!);
    }
}

using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Transcripts;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class SessionTranscriptCleanupTests
{
    [Fact]
    public async Task Cleanup_runs_at_startup_and_periodically_in_bounded_batches_even_when_capture_disabled()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = new FakeTimeProvider(now);
        var store = new FakeFindingStore();
        foreach (var id in Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()))
            await store.FinalizeTranscriptAsync(new RunTranscriptCollector(id, new()).Snapshot(now.AddDays(-8), now.AddDays(-1)), TestContext.Current.CancellationToken);
        using var service = new SessionTranscriptCleanupService(store, Options.Create(new SessionTranscriptOptions
            { Enabled = false, CleanupBatchSize = 1, CleanupIntervalMinutes = 1 }), clock);
        await service.StartAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, await store.TranscriptCleanupObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(1, store.Transcripts.Values.Count(s => s.State == "expired"));
        store.TranscriptCleanupObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await store.TranscriptCleanupObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
        Assert.Equal(2, store.Transcripts.Values.Count(s => s.State == "expired"));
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

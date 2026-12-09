using System.Collections.Immutable;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FixContinuationQueueRetentionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fulfilled_source_remains_retained_through_marker_and_queue_ack_gap(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"fulfilled-retention-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var checkpoints = (IFixContinuationStore)store; var executions = (IRunExecutionStore)store;
            var pr = new PrKey("o", "p", "r", 1); var runId = Guid.NewGuid(); var now = DateTimeOffset.UtcNow; var old = now.AddDays(-10);
            var shell = new ReviewRun(runId, pr, "head", ReviewKind.Full, old, null, false,
                [new("source", "rule", "high", "retained source", "a.cs", 1, 7)]);
            var selection = new FixContinuationSelection(runId, "head", new(AutoFixPublishMode.Suggestion,
                AutoFixCommitGranularity.Single, null, null, 2), ImmutableArray.Create(
                new SelectedFixWork("thread-7", FixOrigin.LlmCommanded, null, new(7, new("a.cs", 1, 1), null, ""), old)
                    { RequiresPlainDelivery = true }))
            {
                Pr = pr, SourceReview = new(shell, new(1, "PR", null, "head", "base", "https://clone", false, "creator", "Creator"),
                    new("bot", "Bot"), new(), [], [], "summary"),
            };
            var checkpoint = await checkpoints.CreateFixContinuationAsync(selection, ct);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(runId, checkpoint.Revision, "thread-7", checkpoint.Progress[0] with
            {
                Status = FixContinuationStatus.Skipped, ThreadId = 7, Outcome = "declined",
                SourceSummaryAttempted = true, SourceSummaryThreadId = 99, SourceReviewPersisted = true,
                PlainDelivery = new("exact delivered reply", 7, old, Attempted: true, Delivered: true),
            }, ct);
            Assert.True(checkpoint.IsComplete);
            await store.SaveRunAsync(shell with { CompletedAt = old.AddMinutes(1), Success = true }, ct);
            await store.SaveRunAsync(new(Guid.NewGuid(), pr, "new", ReviewKind.Full, now, now, true, []), ct);
            var queue = new SqliteReviewQueue(connection);
            Assert.True(queue.TryEnqueue(new(runId, pr, old)).Accepted);
            if (store is FakeFindingStore fake) fake.LiveQueuedRunIds.Add(runId);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            await executions.FinalizeExecutionAsync(runId, now, ct);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Single((await store.GetRunAsync(runId, ct))!.Findings);
            queue.Acknowledge(runId);
            if (store is FakeFindingStore released) released.LiveQueuedRunIds.Remove(runId);
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Null(await checkpoints.GetFixContinuationAsync(runId, ct));
            Assert.True(await executions.IsExecutionFinalizedAsync(runId, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

using System.Collections.Immutable;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FixPlainDeliveryStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Terminal_preparation_with_attempted_plain_output_stays_pending_and_retained_until_delivery(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"plain-delivery-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var checkpoints = (IFixContinuationStore)store;
            var run = Guid.NewGuid(); var pr = new PrKey("o", "p", "r", 1); var now = DateTimeOffset.UtcNow;
            var at = now.AddDays(-10);
            var selection = new FixContinuationSelection(run, "head", new(AutoFixPublishMode.Suggestion,
                AutoFixCommitGranularity.Single, null, null, 2),
                ImmutableArray.Create(new SelectedFixWork("thread-7", FixOrigin.LlmCommanded, null,
                    new(7, new("a.cs", 1, 1), null, "please repair"), at) { RequiresPlainDelivery = true })) { Pr = pr };
            var checkpoint = await checkpoints.CreateFixContinuationAsync(selection, ct);
            await store.SaveRunAsync(new(run, pr, "head", ReviewKind.Full, at, at.AddMinutes(1), true,
                [new("source", "rule", "high", "retained", "a.cs", 1, 7)]), ct);
            await store.SaveRunAsync(new(Guid.NewGuid(), pr, "new", ReviewKind.Full, now, now, true, []), ct);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, checkpoint.Revision, "thread-7",
                checkpoint.Progress[0] with { Status = FixContinuationStatus.Skipped, ThreadId = 7, Outcome = "declined" }, ct);
            Assert.False(checkpoint.IsComplete);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, checkpoint.Revision, "thread-7",
                checkpoint.Progress[0] with { PlainDelivery = new("exact reply", 7, at, Attempted: true) }, ct);
            if (sqlite) { store = new SqliteFindingStore(connection); checkpoints = (IFixContinuationStore)store; }
            var reopened = (await checkpoints.GetFixContinuationAsync(run, ct))!;
            Assert.False(reopened.IsComplete);
            Assert.Equal(at, reopened.Progress[0].PlainDelivery!.SourceCommentAt);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Single((await store.GetRunAsync(run, ct))!.Findings);
            await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision,
                "thread-7", reopened.Progress[0] with { PlainDelivery = reopened.Progress[0].PlainDelivery! with { Attempted = false } }, ct));
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision, "thread-7",
                reopened.Progress[0] with { PlainDelivery = reopened.Progress[0].PlainDelivery! with { Delivered = true } }, ct);
            Assert.True(checkpoint.IsComplete);
            Assert.Equal(FixContinuationStatus.Skipped, checkpoint.Progress[0].Status);
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Null(await store.GetRunAsync(run, ct));
            Assert.Null(await checkpoints.GetFixContinuationAsync(run, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

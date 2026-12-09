using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourceDeliveryStoreTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Source_delivery_reopens_monotonically_and_protects_terminal_source_from_retention(bool sqlite, bool superseded)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-delivery-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var checkpoints = (IFixContinuationStore)store;
            var source = new FakePullRequestSource(); var run = Guid.NewGuid(); var pr = new PrKey("o", "p", "r", 1);
            var now = DateTimeOffset.UtcNow; var old = now.AddDays(-10);
            var shell = new ReviewRun(run, pr, "head-sha", ReviewKind.Full, old, null, false, []);
            var intent = new FixSourceWrite("triage-0", 9, "old-key", new("a.cs", 3, 3),
                FixSourceComment.From(new(source.User.Id, "Bot", true, "old root", old))!,
                FixSourceComment.From(new("human", "Human", false, "question", old)),
                "exact rendered body and per-run provenance", ReviewThreadStatus.Fixed);
            var selection = new FixContinuationSelection(run, "head-sha", new(AutoFixPublishMode.Suggestion,
                AutoFixCommitGranularity.Single, null, null, 2),
                [new("key", FixOrigin.Deterministic, new("a.cs", 1, 1, "new", "why"), null, null)])
            { Pr = pr, SourceReview = new(shell, source.Pr, source.User, new(), [], [], "summary")
                { ThreadOperations = [new(9, TriageOp.Resolve, "reply", ReviewThreadStatus.Fixed)], Writes = [intent] } };
            var checkpoint = await checkpoints.CreateFixContinuationAsync(selection, ct);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, checkpoint.Revision, "key", checkpoint.Progress[0] with
            { Status = FixContinuationStatus.Failed, Outcome = "not edited", SourceSummaryAttempted = true, SourceSummaryThreadId = 1000, SourceReviewPersisted = true }, ct);
            Assert.False(checkpoint.IsComplete);
            var attempted = checkpoint.Progress[0].SourceDeliveries.SetItem(0, new("triage-0", ReplyAttempted: true));
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, checkpoint.Revision, "key", checkpoint.Progress[0] with { SourceDeliveries = attempted }, ct);
            await store.SaveRunAsync(shell with { Success = true, CompletedAt = old.AddMinutes(1) }, ct);
            await store.SaveRunAsync(new(Guid.NewGuid(), pr, "new", ReviewKind.Full, now, now, true, []), ct);
            if (sqlite) { store = new SqliteFindingStore(connection); checkpoints = (IFixContinuationStore)store; }
            var reopened = (await checkpoints.GetFixContinuationAsync(run, ct))!;
            Assert.False(reopened.IsComplete);
            Assert.Equal(intent, Assert.Single(reopened.Selection.SourceReview!.Writes));
            var serializedTargets = System.Text.Json.JsonSerializer.Serialize(reopened.Selection.SourceReview.Writes);
            Assert.DoesNotContain("old root", serializedTargets);
            Assert.DoesNotContain("question", serializedTargets);
            Assert.True(Assert.Single(reopened.Progress[0].SourceDeliveries).ReplyAttempted);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.NotNull(await store.GetRunAsync(run, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision - 1,
                "key", reopened.Progress[0], ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision,
                "key", reopened.Progress[0] with { SourceDeliveries = attempted.SetItem(0, new("triage-0")) }, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision,
                "key", reopened.Progress[0] with { SourceDeliveries = attempted.SetItem(0, new("triage-0", ReplyAttempted: true, ReplySuperseded: true)) }, ct));
            var delivery = new FixSourceDelivery("triage-0", ReplyAttempted: true, ReplyDelivered: true, StatusAttempted: !superseded,
                StatusSettled: true, StatusSuperseded: superseded);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, reopened.Revision, "key",
                reopened.Progress[0] with { SourceDeliveries = attempted.SetItem(0, delivery) }, ct);
            Assert.True(checkpoint.IsComplete);
            await Assert.ThrowsAsync<InvalidOperationException>(() => checkpoints.AdvanceFixContinuationAsync(run, checkpoint.Revision,
                "key", checkpoint.Progress[0] with { SourceDeliveries = attempted.SetItem(0, delivery with { StatusSuperseded = !superseded }) }, ct));
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Null(await store.GetRunAsync(run, ct));
            Assert.Null(await checkpoints.GetFixContinuationAsync(run, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

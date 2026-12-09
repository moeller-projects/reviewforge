using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FixRoutingQueueTests
{
    [Fact]
    public async Task Exact_fix_thread_survives_queue_reopen_snapshots_and_claim()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fix-scope-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow, FixThreadId: 7);
            Assert.True(new SqliteReviewQueue(connection).TryEnqueue(request).Accepted);
            var reopened = new SqliteReviewQueue(connection);
            Assert.Equal(7, reopened.TryGetQueued(request.RunId)!.FixThreadId);
            Assert.Equal(7, Assert.Single(await reopened.GetPendingAsync([request.Pr], ct)).Request.FixThreadId);
            Assert.Equal(7, Assert.Single(await reopened.GetPendingHistoryAsync(10, ct)).Request.FixThreadId);
            await using var reader = reopened.ReadAllAsync(ct).GetAsyncEnumerator(ct);
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal(7, reader.Current.FixThreadId);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

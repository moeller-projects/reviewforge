using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourceCompletionStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Narrow_completion_preserves_every_payload_and_receipt_and_is_identity_fenced(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-complete-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var now = DateTimeOffset.UtcNow;
            var finding = new RichFinding { DedupeKey = "key", RuleId = "rule", Title = "Original", Severity = "high",
                Category = "bug", Description = "Full claim", Anchor = new("a.cs", 1, 1) };
            var observation = FindingObservation.Create(finding);
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.FollowUp,
                now.AddHours(-1), null, false,
                [new("key", "rule", "high", "Original", "a.cs", 1, null, FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
                now.AddMinutes(-2), FindingObservations: [observation]);
            await store.SaveRunAsync(run, ct);
            await store.SetFindingPublicationAttemptedAsync(run.Id, "key", true, ct);
            await store.RecordFindingPublicationAsync(run.Id, "key", 77, true, ct);
            await store.SaveFindingComparisonsAsync(run.Id, run.HeadSha,
                new Dictionary<string, FindingComparison> { ["key"] = new(run.HeadSha, FindingComparisonStatus.NoMatch, [], "Original comparison", now) }, ct);
            var before = (await store.GetRunAsync(run.Id, ct))!;
            foreach (var mismatch in new[] { "id", "pr", "head", "start" })
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteRunAsync(
                    mismatch == "id" ? Guid.NewGuid() : run.Id, mismatch == "pr" ? run.Pr with { PrId = 99 } : run.Pr,
                    mismatch == "head" ? "other" : run.HeadSha, mismatch == "start" ? run.StartedAt.AddTicks(1) : run.StartedAt, now, ct));
            Assert.False((await store.GetRunAsync(run.Id, ct))!.Success);
            await store.CompleteRunAsync(run.Id, run.Pr, run.HeadSha, run.StartedAt, now, ct);
            await store.CompleteRunAsync(run.Id, run.Pr, run.HeadSha, run.StartedAt, now.AddMinutes(1), ct);
            if (sqlite) store = new SqliteFindingStore(connection);
            var completed = (await store.GetRunAsync(run.Id, ct))!;
            Assert.Equal(JsonSerializer.Serialize(before with { Success = true, CompletedAt = now }), JsonSerializer.Serialize(completed));
            Assert.True(Assert.Single(completed.FindingObservations!).NewlyPosted);
            Assert.True(Assert.Single(completed.Findings).PublicationAttempted);
            Assert.True(Assert.Single(completed.Findings).Published);
            Assert.Equal(now.AddMinutes(-2), completed.LastObservedCommentAt);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

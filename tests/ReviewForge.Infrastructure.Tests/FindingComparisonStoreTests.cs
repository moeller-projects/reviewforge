using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FindingComparisonStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"comparison-{Guid.NewGuid():N}.db");
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Metadata_roundtrips_and_rechecks_preserve_publication_and_legacy_history(bool sqlite, bool captured)
    {
        var ct = TestContext.Current.CancellationToken;
        if (sqlite) await new SqliteDatabaseInitializer($"Data Source={_Path};Pooling=False").InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore($"Data Source={_Path};Pooling=False") : new FakeFindingStore();
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Crash", Severity = "high", Category = "bug", Description = "Missing guard" };
        var observation = FindingObservation.Create(finding) with { PublicationAttempted = true, NewlyPosted = true };
        var payloadNode = JsonSerializer.SerializeToNode(finding, JsonOptions)!;
        payloadNode["futureField"] = "preserve";
        var payloadJson = payloadNode.ToJsonString();

        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.Full, now, now, true,
            [new("key", "bug", "high", "Crash", null, null, 42, FindingJson: payloadJson, Published: true, PublicationAttempted: true)],
            FindingObservations: captured ? [observation] : null);
        await store.SaveRunAsync(run, ct);
        var comparison = new FindingComparison("head", FindingComparisonStatus.Duplicate, [7], "Existing defect", now);
        await store.SaveFindingComparisonsAsync(run.Id, "head", new Dictionary<string, FindingComparison> { ["key"] = comparison }, ct);
        if (sqlite) store = new SqliteFindingStore($"Data Source={_Path};Pooling=False");
        var saved = (await store.GetRunAsync(run.Id, ct))!;
        using var persistedJson = JsonDocument.Parse(saved.Findings[0].FindingJson!);
        Assert.Equal("preserve", persistedJson.RootElement.GetProperty("futureField").GetString());
        var payload = JsonSerializer.Deserialize<RichFinding>(saved.Findings[0].FindingJson!, JsonOptions)!;
        Assert.Equal(comparison.Status, payload.Comparison!.Status);
        Assert.Equal(comparison.ThreadIds, payload.Comparison.ThreadIds);
        Assert.True(saved.Findings[0].Published);
        Assert.True(saved.Findings[0].PublicationAttempted);
        Assert.Equal(42, saved.Findings[0].ThreadId);
        if (captured)
        {
            Assert.Equal(comparison.Status, Assert.Single(saved.FindingObservations!).Comparison!.Status);
            Assert.True(saved.FindingObservations![0].PublicationAttempted);
            Assert.True(saved.FindingObservations[0].NewlyPosted);
        }
        else Assert.Null(saved.FindingObservations);
        await store.SaveFindingComparisonsAsync(run.Id, "head", new Dictionary<string, FindingComparison>
            { ["key"] = comparison with { Status = FindingComparisonStatus.NoMatch, ThreadIds = [] } }, ct);
        Assert.False(JsonSerializer.Deserialize<RichFinding>((await store.GetRunAsync(run.Id, ct))!.Findings[0].FindingJson!, JsonOptions)!.IsDuplicate);
        foreach (var invalid in new[] { "other-head", "" })
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveFindingComparisonsAsync(run.Id, invalid,
                new Dictionary<string, FindingComparison> { ["key"] = comparison }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveFindingComparisonsAsync(run.Id, "head",
            new Dictionary<string, FindingComparison> { ["key"] = comparison, ["missing"] = comparison }, ct));
        Assert.False(JsonSerializer.Deserialize<RichFinding>((await store.GetRunAsync(run.Id, ct))!.Findings[0].FindingJson!, JsonOptions)!.IsDuplicate);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveFindingComparisonsAsync(Guid.NewGuid(), "head", new Dictionary<string, FindingComparison> { ["key"] = comparison }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveFindingComparisonsAsync(run.Id, "head", new Dictionary<string, FindingComparison> { ["key"] = comparison with { HeadSha = "other" } }, ct));
        await store.SaveFindingComparisonsAsync(run.Id, "head", new Dictionary<string, FindingComparison>(), ct);
        var malformed = run with { Id = Guid.NewGuid(), Findings = [run.Findings[0] with { FindingJson = "null" }] };
        await store.SaveRunAsync(malformed, ct);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveFindingComparisonsAsync(malformed.Id, "head",
            new Dictionary<string, FindingComparison> { ["key"] = comparison }, ct));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveFindingComparisonsAsync(run.Id, "head",
            new Dictionary<string, FindingComparison> { ["key"] = comparison }, cancelled.Token));
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

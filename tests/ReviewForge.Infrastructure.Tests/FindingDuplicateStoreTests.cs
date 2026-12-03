using Microsoft.Data.Sqlite;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FindingDuplicateStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"duplicates-{Guid.NewGuid():N}.db");
    private string Connection => $"Data Source={_Path};Pooling=False";
    private static ReviewRun Run() => new(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.Full,
        DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1), true, []);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Upserts_keep_overrides_independent_and_validate_run_head(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore runs = sqlite ? new SqliteFindingStore(Connection) : new FakeFindingStore();
        IFindingDuplicateStore store = sqlite ? (IFindingDuplicateStore)runs : new FakeFindingDuplicateStore(runs);
        var run = Run();
        await runs.SaveRunAsync(run, ct);
        Assert.Empty(await store.GetAssessmentsAsync(run.Id, ct));
        Assert.Empty(await store.GetOverridesAsync(run.Id, ct));
        var assessment = new FindingDuplicateAssessment(run.Id, "finding", run.HeadSha,
            FindingDuplicateStatus.Duplicate, [42, 43], "Same issue in existing thread.", DateTimeOffset.UtcNow);
        var value = new FindingDuplicateOverride(run.Id, "finding", run.HeadSha, "dashboard-session", DateTimeOffset.UtcNow);
        await store.SaveAssessmentsAsync([assessment, assessment with { FindingId = "other", Status = FindingDuplicateStatus.Uncertain }], ct);
        await store.SaveOverrideAsync(value, ct);
        await store.SaveOverrideAsync(value, ct);
        await store.SaveAssessmentsAsync([assessment with { Status = FindingDuplicateStatus.NoMatch, ThreadIds = [], Reason = "No match." }], ct);
        await store.SaveAssessmentsAsync([], ct);
        if (sqlite) store = new SqliteFindingStore(Connection);
        var saved = await store.GetAssessmentsAsync(run.Id, ct);
        Assert.Equal(2, saved.Count);
        Assert.Equal(FindingDuplicateStatus.NoMatch, saved.Single(a => a.FindingId == "finding").Status);
        var other = saved.Single(a => a.FindingId == "other");
        Assert.Equal(new[] { 42, 43 }, other.ThreadIds);
        Assert.Equal(assessment.CheckedAt, other.CheckedAt);
        Assert.Equal(assessment.Reason, other.Reason);
        Assert.Equal(value, Assert.Single(await store.GetOverridesAsync(run.Id, ct)));
        foreach (var invalid in new[] { assessment with { RunId = Guid.NewGuid() }, assessment with { HeadSha = "changed" } })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAssessmentsAsync([assessment with { Reason = "must roll back" }, invalid], ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.SaveOverrideAsync(value with { RunId = invalid.RunId, HeadSha = invalid.HeadSha }, ct));
        }
        Assert.Equal("No match.", (await store.GetAssessmentsAsync(run.Id, ct)).Single(a => a.FindingId == "finding").Reason);
        Assert.Empty(await store.GetAssessmentsAsync(Guid.NewGuid(), ct));
        Assert.Empty(await store.GetOverridesAsync(Guid.NewGuid(), ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Invalid_payloads_are_rejected_without_writing(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore runs = sqlite ? new SqliteFindingStore(Connection) : new FakeFindingStore();
        IFindingDuplicateStore store = sqlite ? (IFindingDuplicateStore)runs : new FakeFindingDuplicateStore(runs);
        var run = Run();
        await runs.SaveRunAsync(run, ct);
        var value = new FindingDuplicateAssessment(run.Id, "finding", run.HeadSha, FindingDuplicateStatus.Duplicate, [42], "match", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveAssessmentsAsync(null!, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAssessmentsAsync([value with { FindingId = " " }], ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveAssessmentsAsync([value with { ThreadIds = null! }], ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveAssessmentsAsync([value with { Reason = null! }], ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.SaveAssessmentsAsync([value with { Status = (FindingDuplicateStatus)99 }], ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SaveOverrideAsync(null!, ct));
        var permitted = new FindingDuplicateOverride(run.Id, "finding", run.HeadSha, "actor", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveOverrideAsync(permitted with { Actor = " " }, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveOverrideAsync(permitted with { FindingId = " " }, ct));
        // Explicit permission does not require an existing match and survives future matches.
        await store.SaveOverrideAsync(permitted, ct);
        await store.SaveAssessmentsAsync([value with { Status = FindingDuplicateStatus.NoMatch, ThreadIds = [] }], ct);
        await store.SaveAssessmentsAsync([value], ct);
        Assert.Equal(permitted, Assert.Single(await store.GetOverridesAsync(run.Id, ct)));
        await runs.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "next" }, ct);
        Assert.Single(await store.GetAssessmentsAsync(run.Id, ct));
    }

    [Fact]
    public async Task Schema_upgrade_is_additive_repeatable_and_pruning_cascades()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = new SqliteFindingStore(Connection);
        var run = Run();
        await original.SaveRunAsync(run, ct);
        await using (var connection = new SqliteConnection(Connection))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE FindingDuplicateAssessments; DROP TABLE FindingDuplicateOverrides";
            await command.ExecuteNonQueryAsync(ct);
        }
        var upgraded = new SqliteFindingStore(Connection);
        Assert.NotNull(await upgraded.GetRunAsync(run.Id, ct));
        await upgraded.SaveAssessmentsAsync([new(run.Id, "finding", run.HeadSha, FindingDuplicateStatus.Duplicate, [42], "match", DateTimeOffset.UtcNow)], ct);
        await upgraded.SaveOverrideAsync(new(run.Id, "finding", run.HeadSha, "actor", DateTimeOffset.UtcNow), ct);
        upgraded = new SqliteFindingStore(Connection);
        Assert.Single(await upgraded.GetAssessmentsAsync(run.Id, ct));
        Assert.Single(await upgraded.GetOverridesAsync(run.Id, ct));
        await upgraded.SaveRunAsync(Run() with { HeadSha = "new" }, ct);
        Assert.Equal(1, await upgraded.PruneAsync(DateTimeOffset.UtcNow, 0, ct));
        Assert.Empty(await upgraded.GetAssessmentsAsync(run.Id, ct));
        Assert.Empty(await upgraded.GetOverridesAsync(run.Id, ct));
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

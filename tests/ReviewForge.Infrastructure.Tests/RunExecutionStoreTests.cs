using Microsoft.Data.Sqlite;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Profiling;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class RunExecutionStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"execution-marker-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_Path};Pooling=False";

    public RunExecutionStoreTests()
        => new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();

    [Fact]
    public async Task Finalization_survives_restart_without_any_diagnostic_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        IRunExecutionStore store = new SqliteFindingStore(ConnectionString);
        var id = Guid.NewGuid();
        Assert.False(await store.IsExecutionFinalizedAsync(id, ct));
        await store.FinalizeExecutionAsync(id, DateTimeOffset.UtcNow, ct);
        await store.FinalizeExecutionAsync(id, DateTimeOffset.UtcNow.AddDays(1), ct);
        store = new SqliteFindingStore(ConnectionString);
        Assert.True(await store.IsExecutionFinalizedAsync(id, ct));
        Assert.False(await store.IsExecutionFinalizedAsync(Guid.NewGuid(), ct));
    }

    [Fact]
    public async Task Legacy_finalized_profiles_remain_recovery_markers_even_after_expiry()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString);
        var profile = new ModelProfileCollector(Guid.NewGuid()).Snapshot();
        await store.BeginModelProfileAsync(profile, ct);
        Assert.False(await store.IsExecutionFinalizedAsync(profile.RunId, ct));
        var now = DateTimeOffset.UtcNow;
        await store.FinalizeModelProfileAsync(profile, now, now.AddDays(1), true, ct);
        await store.ExpireModelProfilesAsync(now.AddDays(2), 10, ct);
        Assert.True(await new SqliteFindingStore(ConnectionString).IsExecutionFinalizedAsync(profile.RunId, ct));
    }

    [Fact]
    public async Task First_finalization_timestamp_is_immutable_and_cancellation_does_not_write()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString);
        var id = Guid.NewGuid();
        var first = DateTimeOffset.UtcNow;
        await store.FinalizeExecutionAsync(id, first, ct);
        await store.FinalizeExecutionAsync(id, first.AddDays(1), ct);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT CompletedTicks FROM RunExecutions WHERE RunId=$run";
        command.Parameters.AddWithValue("$run", id.ToString("D"));
        Assert.Equal(first.UtcTicks, Convert.ToInt64(await command.ExecuteScalarAsync(ct)));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var other = Guid.NewGuid();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.FinalizeExecutionAsync(other, first, cancelled.Token));
        Assert.False(await store.IsExecutionFinalizedAsync(other, ct));
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

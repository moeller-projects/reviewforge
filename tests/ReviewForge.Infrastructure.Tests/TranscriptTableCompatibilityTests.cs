using Microsoft.Data.Sqlite;
using ReviewForge.Core.Domain;
using ReviewForge.Infrastructure.Persistence;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

/// <summary>Old transcript tables are retained but never created or touched by the refactored store.
/// Operators remove the data explicitly (see the retirement runbook); startup must not drop it.</summary>
public sealed class TranscriptTableCompatibilityTests : IDisposable
{
    private static readonly PrKey Key = new("org", "proj", "repo", 7);
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"transcript-compat-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_Path};Pooling=False";

    [Fact]
    public async Task Fresh_database_creates_no_transcript_tables()
    {
        var ct = TestContext.Current.CancellationToken;
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name FROM sqlite_master WHERE type='table'
            AND name IN ('SessionTranscripts','SessionTranscriptMessages')
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.False(await reader.ReadAsync(ct));
    }

    [Fact]
    public async Task Existing_database_with_old_transcript_tables_stays_usable_and_untouched()
    {
        var ct = TestContext.Current.CancellationToken;
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);
        await SeedLegacyTranscriptSchemaAsync(ct);
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, true, []);
        var store = new SqliteFindingStore(ConnectionString);
        await store.SaveRunAsync(run, ct);
        await store.FinalizeExecutionAsync(run.Id, DateTimeOffset.UtcNow, ct);

        var reopened = new SqliteFindingStore(ConnectionString);
        Assert.NotNull(await reopened.GetRunAsync(run.Id, ct));
        Assert.True(await reopened.IsExecutionFinalizedAsync(run.Id, ct));

        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM SessionTranscripts WHERE RunId='legacy-run'),
                   (SELECT COUNT(*) FROM SessionTranscriptMessages WHERE RunId='legacy-run')
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(1L, reader.GetInt64(0));
        Assert.Equal(1L, reader.GetInt64(1));
    }

    private async Task SeedLegacyTranscriptSchemaAsync(CancellationToken ct)
    {
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE SessionTranscripts (
                RunId TEXT NOT NULL PRIMARY KEY, State TEXT NOT NULL, ExpiresTicks INTEGER NOT NULL,
                HeaderJson TEXT NOT NULL);
            CREATE TABLE SessionTranscriptMessages (
                RunId TEXT NOT NULL, Sequence INTEGER NOT NULL, MessageJson TEXT NOT NULL,
                PRIMARY KEY (RunId, Sequence));
            INSERT INTO SessionTranscripts VALUES ('legacy-run','available',123,'{}');
            INSERT INTO SessionTranscriptMessages VALUES ('legacy-run',1,'{"kind":"text"}');
            """;
        await command.ExecuteNonQueryAsync(ct);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

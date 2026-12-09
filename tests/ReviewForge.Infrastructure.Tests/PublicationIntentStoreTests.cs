using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Text.Json;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class PublicationIntentStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"reviewforge-publication-intent-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_Path};Pooling=False";
    private static readonly PrKey Key = new("org", "project", "repo", 1);

    public PublicationIntentStoreTests()
        => new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Intent_roundtrips_without_inventing_observations_and_survives_stale_finalization(bool sqlite, bool captured)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(ConnectionString) : new FakeFindingStore();
        var finding = new RichFinding { RuleId = "r", Title = "finding", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" };
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            true, [new("key", "r", "high", "finding", null, null, null)], Pipeline: "Review",
            FindingObservations: captured ? [FindingObservation.Create(finding)] : null);
        await store.SaveRunAsync(run, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetFindingPublicationAttemptedAsync(run.Id, "missing", true, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetFindingPublicationAttemptedAsync(Guid.NewGuid(), "key", true, ct));
        await store.SetFindingPublicationAttemptedAsync(run.Id, "key", true, ct);
        await store.SaveRunAsync(run with { FindingObservations = null }, ct);
        if (sqlite) store = new SqliteFindingStore(ConnectionString);
        var saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.True(Assert.Single(saved.Findings).PublicationAttempted);
        Assert.True(Assert.Single((await store.GetRecentRunsAsync(Key, 1, ct))[0].Findings).PublicationAttempted);
        if (captured) Assert.True(Assert.Single(saved.FindingObservations!).PublicationAttempted);
        else Assert.Null(saved.FindingObservations);
        await store.SetFindingPublicationAttemptedAsync(run.Id, "key", false, ct);
        saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.False(Assert.Single(saved.Findings).PublicationAttempted);
        if (captured) Assert.False(Assert.Single(saved.FindingObservations!).PublicationAttempted);
        else Assert.Null(saved.FindingObservations);
        await store.SetFindingPublicationAttemptedAsync(run.Id, "key", true, ct);
        await store.RecordFindingPublicationAsync(run.Id, "key", 42, true, ct);
        saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.True(Assert.Single(saved.Findings).Published);
        Assert.Equal(42, saved.Findings[0].ThreadId);
        if (sqlite) Assert.True(Assert.Single((await store.GetLastCompletedRunAsync(Key, ct))!.Findings!).PublicationAttempted);
    }

    [Fact]
    public async Task Intent_and_observation_updates_rollback_together()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString);
        var finding = new RichFinding { RuleId = "r", Title = "finding", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" };
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            true, [new("key", "r", "high", "finding", null, null, null)], FindingObservations: [FindingObservation.Create(finding)]);
        await store.SaveRunAsync(run, ct);
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailIntentAudit BEFORE UPDATE OF FindingObservationsJson ON Runs BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
            await command.ExecuteNonQueryAsync(ct);
        }
        await Assert.ThrowsAsync<DbUpdateException>(() => store.SetFindingPublicationAttemptedAsync(run.Id, "key", true, ct));
        var saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.False(Assert.Single(saved.Findings).PublicationAttempted);
        Assert.False(Assert.Single(saved.FindingObservations!).PublicationAttempted);
    }

    [Fact]
    public async Task Publication_intent_roundtrips_without_reconstructing_observations()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString);
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            true, [new("key", "r", "high", "finding", null, null, null)]);
        await store.SaveRunAsync(run, ct);
        store = new SqliteFindingStore(ConnectionString);
        var saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.False(Assert.Single(saved.Findings).PublicationAttempted);
        Assert.Null(saved.FindingObservations);
        await store.SetFindingPublicationAttemptedAsync(run.Id, "key", true, ct);
        store = new SqliteFindingStore(ConnectionString);
        Assert.True(Assert.Single((await store.GetRunAsync(run.Id, ct))!.Findings).PublicationAttempted);
    }

    private static ReviewRun CapturedRun()
    {
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug", Description = "claim", Anchor = new("a.cs", 3, 3) };
        return new(Guid.NewGuid(), Key, "head", ReviewKind.Full, DateTimeOffset.UtcNow.AddDays(-3), DateTimeOffset.UtcNow.AddDays(-2), true,
            [new("key", "bug", "high", "Issue", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            FindingObservations: [FindingEvidence.Model(finding)]);
    }
    private static FindingPublicationIntent Frozen(ReviewRun run, bool update)
        => new(1, run.HeadSha, "bot", run.FindingObservations![0].Id.ToString("N"), "key",
            new(new("a.cs", 3, 3), "literal root", update ? 7 : null, update ? new("a.cs", 1, 1) : null,
                update ? "old root" : null, "literal update"),
            update ? FixSourceComment.From(new("bot", "bot", true, "old root", DateTimeOffset.UtcNow)) : null,
            update ? ReviewThreadStatus.Active : null, false);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Frozen_operations_are_create_once_attempt_bound_atomic_receipts_and_retention_owned(bool sqlite, bool update)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(ConnectionString) : new FakeFindingStore();
        var run = CapturedRun();
        var intent = Frozen(run, update);
        await store.SaveRunAsync(run, ct);
        var decisions = (IFindingDecisionStore)store;
        await decisions.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, intent.FindingId, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1), 0, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AttemptFindingPublicationAsync(run.Id, intent, ct));
        Assert.Equal(intent, await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct));
        Assert.Equal(intent, await store.CreateFindingPublicationIntentAsync(run.Id,
            intent with { Target = intent.Target with { NewBody = "replacement body", ExistingThreadId = update ? 99 : null } }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AttemptFindingPublicationAsync(run.Id, intent with { WriterId = "other" }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecordFindingPublicationAsync(run.Id, "key", update ? 7 : 99, false, ct));
        await store.SaveRunAsync(run with { Id = Guid.NewGuid(), StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow }, ct);
        Assert.Equal(0, await store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-1), 0, ct));
        Assert.Single(await decisions.GetFindingDecisionsAsync(run.Id, ct));
        await store.AttemptFindingPublicationAsync(run.Id, intent, ct);
        await store.SaveRunAsync(run with { FindingObservations = null }, ct);
        if (sqlite) store = new SqliteFindingStore(ConnectionString);
        var pending = (await store.GetRunAsync(run.Id, ct))!;
        Assert.Equal(intent, pending.Findings[0].PublicationIntent);
        Assert.True(pending.Findings[0].PublicationAttempted);
        Assert.Equal(intent, (await store.GetRecentRunsAsync(Key, 10, ct)).Single(r => r.Id == run.Id).Findings[0].PublicationIntent);
        if (update) await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecordFindingPublicationAsync(run.Id, "key", 99, true, ct));
        await store.RecordFindingPublicationAsync(run.Id, "key", update ? 7 : 99, update, ct); // Attribution comes from the operation, not caller hints.
        await store.SaveRunAsync(run, ct); // A stale finalizer cannot erase the store-owned receipt/attribution.
        if (sqlite) store = new SqliteFindingStore(ConnectionString);
        var saved = (await store.GetRunAsync(run.Id, ct))!;
        Assert.True(saved.Findings[0].Published);
        Assert.True(saved.FindingObservations![0].PublicationAttempted);
        Assert.Equal(!update, saved.FindingObservations[0].NewlyPosted);
        Assert.Equal(intent, saved.Findings[0].PublicationIntent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecordFindingPublicationAsync(run.Id, "key", 100, true, ct));
        Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-1), 0, ct));
        Assert.Null(await store.GetRunAsync(run.Id, ct));
        Assert.Empty(await decisions.GetFindingDecisionsAsync(run.Id, ct));
    }

    [Fact]
    public async Task New_operation_receipt_and_root_attribution_rollback_together_then_reopen_reconciles()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString);
        var run = CapturedRun();
        var intent = Frozen(run, false);
        await store.SaveRunAsync(run, ct);
        await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct);
        await store.AttemptFindingPublicationAsync(run.Id, intent, ct);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailReceiptAudit BEFORE UPDATE OF FindingObservationsJson ON Runs BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
        await command.ExecuteNonQueryAsync(ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.RecordFindingPublicationAsync(run.Id, "key", 42, true, ct));
        store = new SqliteFindingStore(ConnectionString);
        var pending = (await store.GetRunAsync(run.Id, ct))!;
        Assert.False(pending.Findings[0].Published);
        Assert.Null(pending.Findings[0].ThreadId);
        Assert.False(pending.FindingObservations![0].NewlyPosted);
        command.CommandText = "DROP TRIGGER FailReceiptAudit";
        await command.ExecuteNonQueryAsync(ct);
        var source = new FakePullRequestSource { User = new("bot", "bot"), Threads = [new(42, "key", ReviewThreadStatus.Active,
            [new("bot", "bot", true, intent.Target.NewBody, DateTimeOffset.UtcNow)], intent.Target.NewAnchor)] };
        var publisher = new FindingPublisher(store, source, store, new FakeChatClientFactory(new ScriptedChatClient()));
        Assert.Equal(1, (await publisher.ReconcileAsync(run.Id, [intent.FindingId], () => true, ct)).AlreadyPostedCount);
        Assert.True((await new SqliteFindingStore(ConnectionString).GetRunAsync(run.Id, ct))!.FindingObservations![0].NewlyPosted);
        Assert.Empty(source.PostedFindings);
    }

    [Fact]
    public async Task Populated_upgrade_preserves_legacy_attempts_without_inventing_frozen_intents()
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<FindingStoreDbContext>().UseSqlite(ConnectionString).Options;
        await using (var db = new FindingStoreDbContext(options))
            await db.GetService<IMigrator>().MigrateAsync("20261208135933_AddDecisionOrigin", ct);
        await using (var connection = new SqliteConnection(ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,StartedAt,StartedAtUtcTicks,Success) VALUES ('11111111-1111-1111-1111-111111111111','org','project','repo',1,'old','Full','ReviewDraft','2026-01-01',0,1); INSERT INTO Findings (RunId,DedupeKey,RuleId,Severity,Title,Published,PublicationAttempted) VALUES ('11111111-1111-1111-1111-111111111111','key','bug','high','Issue',0,1);";
            await command.ExecuteNonQueryAsync(ct);
        }
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);
        var store = new SqliteFindingStore(ConnectionString);
        var legacy = (await store.GetRunAsync(Guid.Parse("11111111-1111-1111-1111-111111111111"), ct))!;
        Assert.True(legacy.Findings[0].PublicationAttempted);
        Assert.Null(legacy.Findings[0].PublicationIntent);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateFindingPublicationIntentAsync(legacy.Id, Frozen(CapturedRun(), false) with { HeadSha = "old" }, ct));
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(ct);
        Assert.Null((await new SqliteFindingStore(ConnectionString).GetRunAsync(legacy.Id, ct))!.Findings[0].PublicationIntent);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Retirement_is_exact_unattempted_terminal_survives_stale_save_and_releases_retention(bool sqlite, bool update)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(ConnectionString) : new FakeFindingStore();
        var run = CapturedRun(); var intent = Frozen(run, update);
        await store.SaveRunAsync(run, ct);
        await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, intent.FindingId, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1), 0, ct);
        await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct);
        await Assert.ThrowsAsync<ArgumentException>(() => store.RetireFindingPublicationAsync(run.Id, intent, "approval-conflict", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RetireFindingPublicationAsync(run.Id, intent with { WriterId = "other" }, "head-changed", ct));
        await store.AttemptFindingPublicationAsync(run.Id, intent, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RetireFindingPublicationAsync(run.Id, intent, "head-changed", ct));
        await store.SaveRunAsync(run, ct);
        Assert.True((await store.GetRunAsync(run.Id, ct))!.Findings[0].PublicationAttempted);
        await store.SetFindingPublicationAttemptedAsync(run.Id, "key", false, ct); // Positive local prewrite cancellation, not recovery inference.
        await store.RetireFindingPublicationAsync(run.Id, intent, "target-changed", ct);
        await store.RetireFindingPublicationAsync(run.Id, intent, "target-changed", ct);
        await store.SaveRunAsync(run, ct);
        if (sqlite) store = new SqliteFindingStore(ConnectionString);
        Assert.Equal("target-changed", (await store.GetRunAsync(run.Id, ct))!.Findings[0].PublicationRetiredReason);
        Assert.Equal("target-changed", (await store.GetRecentRunsAsync(Key, 10, ct))[0].Findings[0].PublicationRetiredReason);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RetireFindingPublicationAsync(run.Id, intent, "head-changed", ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AttemptFindingPublicationAsync(run.Id, intent, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.RecordFindingPublicationAsync(run.Id, "key", update ? 7 : 99, true, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkFindingPublishedAsync(run.Id, "key", 99, ct));
        await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "new", StartedAt = DateTimeOffset.UtcNow, CompletedAt = DateTimeOffset.UtcNow }, ct);
        Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow.AddDays(-1), 0, ct));
        Assert.Null(await store.GetRunAsync(run.Id, ct));
        Assert.Empty(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
    }

    [Fact]
    public async Task Retirement_storage_failure_rolls_back_without_erasing_original_operation()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new SqliteFindingStore(ConnectionString); var run = CapturedRun(); var intent = Frozen(run, false);
        await store.SaveRunAsync(run, ct); await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct);
        await using var connection = new SqliteConnection(ConnectionString); await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailRetirement BEFORE UPDATE OF PublicationRetiredReason ON Findings BEGIN SELECT RAISE(ABORT,'unavailable'); END;";
        await command.ExecuteNonQueryAsync(ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => store.RetireFindingPublicationAsync(run.Id, intent, "head-changed", ct));
        var row = (await new SqliteFindingStore(ConnectionString).GetRunAsync(run.Id, ct))!.Findings[0];
        Assert.Null(row.PublicationRetiredReason); Assert.Equal(intent, row.PublicationIntent); Assert.False(row.PublicationAttempted);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

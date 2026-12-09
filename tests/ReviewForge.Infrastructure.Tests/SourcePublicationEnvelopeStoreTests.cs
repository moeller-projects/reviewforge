using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourcePublicationEnvelopeStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Zero_fix_envelope_is_revision_fenced_isolated_and_retained_until_delivery(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-envelope-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var now = DateTimeOffset.UtcNow;
            var source = new FakePullRequestSource();
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full,
                now.AddDays(-10), null, false, [], FindingObservations: []);
            await store.SaveRunAsync(run, ct);
            var write = new FixSourceWrite("reply", 9, "key", new("a.cs", 1, 1),
                FixSourceComment.From(new(source.User.Id, "Bot", true, "root", now))!, null, "literal reply", null);
            var snapshot = new SourcePublicationSnapshot(run, source.Pr, source.User, new() { GoodPractices = ["original"] }, [], [1], [write], []);
            var created = await store.CreateSourcePublicationAsync(SourcePublicationEnvelope.Create(snapshot), ct);
            Assert.False(created.IsComplete);
            snapshot.Writes[0] = write with { Body = "changed caller array" };
            snapshot.Narrative.GoodPractices![0] = "changed"; snapshot.RequiredCriteriaIds[0] = 99;
            created.Snapshot.Writes[0] = write with { Body = "changed returned array" };
            var detached = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            Assert.Equal(write, Assert.Single(detached.Snapshot.Writes));
            Assert.Equal("original", detached.Snapshot.Narrative.GoodPractices![0]);
            Assert.Equal(1, detached.Snapshot.RequiredCriteriaIds[0]);
            var progress = created.Progress with { SourceReviewPersisted = true };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, progress, ct));
            await store.SaveRunAsync(run with { Success = true, CompletedAt = now.AddDays(-9) }, ct);
            created = await store.AdvanceSourcePublicationAsync(run.Id, 0, progress, ct);
            Assert.False(created.IsComplete);
            await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "new", StartedAt = now, CompletedAt = now, Success = true }, ct);
            if (sqlite) store = new SqliteFindingStore(connection);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, progress, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 1,
                progress with { SourceReviewPersisted = false }, ct));
            created = await store.AdvanceSourcePublicationAsync(run.Id, 1, progress with
            { Deliveries = [new("reply", ReplyAttempted: true, ReplyDelivered: true)], SummaryBody = "frozen summary", SummaryAttempted = true, SummaryThreadId = 99, SourceCompleted = true }, ct);
            Assert.True(created.IsComplete);
            Assert.True((await store.GetRunAsync(run.Id, ct))!.Success);
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Null(await store.GetSourcePublicationAsync(run.Id, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_payload_binding_and_progress_survive_reopen_and_cannot_be_overwritten(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-envelope-binding-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var now = DateTimeOffset.UtcNow; var source = new FakePullRequestSource();
            var payload = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug", Description = "claim", Anchor = new("a.cs", 3, 3) };
            var observation = FindingEvidence.Model(payload);
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now.AddDays(-10), null, false,
                [new("key", "bug", "high", "Issue", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)))], FindingObservations: [observation]);
            var intent = new FindingPublicationIntent(1, run.HeadSha, source.User.Id, observation.Id.ToString("N"), "key",
                new(new("a.cs", 3, 3), "literal root", null, null, null, "literal update"), null, null, false);
            var snapshot = new SourcePublicationSnapshot(run, source.Pr, source.User, new(), [], [], [], [new(intent, 1, DecisionOrigin.Human, "header-key")]);
            var initial = SourcePublicationEnvelope.Create(snapshot);
            await store.SaveRunAsync(run, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateSourcePublicationAsync(initial, ct));
            Assert.Null(await store.GetSourcePublicationAsync(run.Id, ct));
            await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, intent.FindingId, run.HeadSha,
                FindingDecisionState.Approved, null, "header-key", now, 1), 0, ct);
            var e = await store.CreateSourcePublicationAsync(initial, ct);
            e = await store.AdvanceSourcePublicationAsync(run.Id, 0, e.Progress with { SummaryBody = "literal summary", SummaryAttempted = true, SummaryThreadId = 9 }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 1, e.Progress with { SourceReviewPersisted = true, SourceCompleted = true }, ct));
            await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct);
            await store.AttemptFindingPublicationAsync(run.Id, intent, ct);
            await store.RecordFindingPublicationAsync(run.Id, "key", 42, true, ct);
            await store.SaveRunAsync(run with { CompletedAt = now, Success = true }, ct);
            await store.SaveRunAsync(run, ct); // Frozen in-flight resurrection must not roll back durable source completion.
            Assert.True((await store.GetRunAsync(run.Id, ct))!.Success);
            Assert.Equal(now, (await store.GetRunAsync(run.Id, ct))!.CompletedAt);
            await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "new", StartedAt = now, CompletedAt = now, Success = true }, ct);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Single(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
            if (sqlite) store = new SqliteFindingStore(connection);
            var retry = await store.CreateSourcePublicationAsync(initial, ct);
            Assert.Equal(1, retry.Revision); Assert.Equal(9, retry.Progress.SummaryThreadId);
            Assert.Equal(CandidateOrigin.Model, retry.Snapshot.Run.FindingObservations![0].Origin);
            Assert.NotNull(retry.Snapshot.Run.FindingObservations[0].ValidatedLocation);
            Assert.Equal(intent, retry.Snapshot.Findings[0].Intent);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveRunAsync(run with { HeadSha = "new" }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateSourcePublicationAsync(initial with
                { Snapshot = initial.Snapshot with { Narrative = new() { ReviewSummary = "different frozen narrative" } } }, ct));
            var completed = await store.AdvanceSourcePublicationAsync(run.Id, 1, retry.Progress with { SourceReviewPersisted = true, SourceCompleted = true }, ct);
            Assert.True(completed.IsComplete);
            Assert.True((await store.GetRunAsync(run.Id, ct))!.Findings[0].Published);
            Assert.Equal(42, (await store.GetRunAsync(run.Id, ct))!.Findings[0].ThreadId);
            Assert.True((await store.GetRunAsync(run.Id, ct))!.FindingObservations![0].NewlyPosted);
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Empty(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_expected_revision_has_one_winner_without_lost_progress(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-envelope-cas-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false, [], FindingObservations: []);
            await store.SaveRunAsync(run, ct);
            var initial = await store.CreateSourcePublicationAsync(SourcePublicationEnvelope.Create(new(run, source.Pr, source.User, new(), [], [], [], [])), ct);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> Advance(string body)
            {
                await start.Task;
                try { await store.AdvanceSourcePublicationAsync(run.Id, 0, initial.Progress with { SummaryBody = body }, ct); return true; }
                catch (InvalidOperationException) { return false; }
            }
            var one = Task.Run(() => Advance("one"), ct); var two = Task.Run(() => Advance("two"), ct);
            start.SetResult();
            var winners = await Task.WhenAll(one, two);
            Assert.Equal(1, winners.Count(w => w));
            var current = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            Assert.Equal(1, current.Revision); Assert.Equal(winners[0] ? "one" : "two", current.Progress.SummaryBody);
            Assert.Equal(current.Progress.SummaryBody, (await store.CreateSourcePublicationAsync(initial, ct)).Progress.SummaryBody);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Fact]
    public async Task Populated_upgrade_and_down_up_preserve_old_source_and_draft_attempts_without_backfill()
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-envelope-upgrade-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await using var db = SqliteDatabaseInitializer.CreateContext(connection);
            await db.GetService<IMigrator>().MigrateAsync("20261208135934_AddFindingPublicationIntent", ct);
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow; var id = Guid.NewGuid();
            var shell = new ReviewRun(id, new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false, []);
            var selection = new FixContinuationSelection(id, "head-sha", new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.Single, null, null, 2),
                [new("key", FixOrigin.Deterministic, new("a.cs", 1, 1, "new", "why"), null, null)])
                { Pr = shell.Pr, SourceReview = new(shell, source.Pr, source.User, new(), [], [], "legacy literal summary") };
            var checkpoint = FixContinuation.Create(selection);
            var candidate = FindingObservation.Create(new RichFinding { DedupeKey = "old-draft", RuleId = "homoglyph/mixed-script-identifier",
                Title = "legacy", Severity = "high", Category = "bug", Description = "claim" }) with
                { Verification = FindingVerificationStatus.Deterministic, VerificationProvenance = "homoglyph-analyzer" };
            var legacyObservations = JsonSerializer.Serialize(new[] { candidate }, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                .Replace("\"origin\":0,", "", StringComparison.Ordinal).Replace("\"validatedLocation\":null,", "", StringComparison.Ordinal);
            await using (var sql = new SqliteConnection(connection))
            {
                await sql.OpenAsync(ct); await using var command = sql.CreateCommand();
                command.CommandText = """
                    INSERT INTO Runs (Id,Org,Project,RepositoryId,PrId,HeadSha,Kind,Pipeline,StartedAt,StartedAtUtcTicks,Success,FindingObservationsJson)
                    VALUES ($run,'o','p','r',1,'head-sha','Full','Review','2026-01-01',0,0,$observations);
                    INSERT INTO FixContinuations (RunId,SelectionJson,ProgressJson,Revision,Completed) VALUES ($run,$selection,$progress,0,0);
                    INSERT INTO Findings (RunId,DedupeKey,RuleId,Severity,Title,Published,PublicationAttempted)
                    VALUES ($run,'old-draft','homoglyph/mixed-script-identifier','high','old label',0,1);
                    INSERT INTO FindingDecisions (RunId,FindingId,HeadSha,State,Reason,Actor,DecidedAt,Version,Origin)
                    VALUES ($run,$finding,'head-sha','Approved',NULL,'policy:auto','2026-01-01',1,'Unknown');
                    """;
                command.Parameters.AddWithValue("$run", id);
                command.Parameters.AddWithValue("$selection", JsonSerializer.Serialize(selection));
                command.Parameters.AddWithValue("$progress", JsonSerializer.Serialize(checkpoint.Progress));
                command.Parameters.AddWithValue("$observations", legacyObservations);
                command.Parameters.AddWithValue("$finding", candidate.Id.ToString("N"));
                await command.ExecuteNonQueryAsync(ct);
            }
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var store = new SqliteFindingStore(connection);
            Assert.Null(await store.GetSourcePublicationAsync(id, ct));
            var legacy = (await store.GetFixContinuationAsync(id, ct))!;
            Assert.Equal(JsonSerializer.Serialize(selection), JsonSerializer.Serialize(legacy.Selection));
            var run = (await store.GetRunAsync(id, ct))!;
            Assert.True(run.Findings[0].PublicationAttempted); Assert.Null(run.Findings[0].PublicationIntent);
            Assert.Null(run.Findings[0].PublicationRetiredReason);
            Assert.Equal(CandidateOrigin.Unknown, Assert.Single(run.FindingObservations!).Origin);
            Assert.Null(run.FindingObservations![0].ValidatedLocation);
            Assert.Equal(FindingVerificationStatus.Deterministic, run.FindingObservations[0].Verification);
            Assert.Equal(DecisionOrigin.Unknown, Assert.Single(await store.GetFindingDecisionsAsync(id, ct)).Origin);
            await db.GetService<IMigrator>().MigrateAsync("20261208135934_AddFindingPublicationIntent", ct);
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            Assert.Null(await store.GetSourcePublicationAsync(id, ct));
            Assert.Equal(JsonSerializer.Serialize(selection), JsonSerializer.Serialize((await store.GetFixContinuationAsync(id, ct))!.Selection));
            Assert.True((await store.GetRunAsync(id, ct))!.Findings[0].PublicationAttempted);
            Assert.False(db.Database.HasPendingModelChanges());
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Fact]
    public async Task Malformed_storage_and_failed_revision_transaction_never_become_completed_or_legacy_fallback()
    {
        var path = Path.Combine(Path.GetTempPath(), $"source-envelope-atomic-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var store = new SqliteFindingStore(connection); var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false, [], FindingObservations: []);
            await store.SaveRunAsync(run, ct);
            var initial = await store.CreateSourcePublicationAsync(SourcePublicationEnvelope.Create(new(run, source.Pr, source.User, new(), [], [], [], [])), ct);
            await using var db = new SqliteConnection(connection); await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailSource BEFORE UPDATE ON SourcePublications BEGIN SELECT RAISE(ABORT,'unavailable'); END;";
            await command.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<SqliteException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, initial.Progress with { SummaryBody = "literal", SummaryAttempted = true }, ct));
            Assert.Equal(0, (await new SqliteFindingStore(connection).GetSourcePublicationAsync(run.Id, ct))!.Revision);
            command.CommandText = "DROP TRIGGER FailSource; UPDATE SourcePublications SET EnvelopeJson=json_set(EnvelopeJson,'$.format',99);";
            await command.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetSourcePublicationAsync(run.Id, ct));
            command.CommandText = "UPDATE SourcePublications SET EnvelopeJson='malformed';"; await command.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<JsonException>(() => store.GetSourcePublicationAsync(run.Id, ct));
            command.CommandText = "UPDATE SourcePublications SET EnvelopeJson=$json,Revision=1;";
            command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(initial, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            await command.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetSourcePublicationAsync(run.Id, ct));
            command.CommandText = "UPDATE SourcePublications SET Revision=0,Completed=1;"; await command.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetSourcePublicationAsync(run.Id, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

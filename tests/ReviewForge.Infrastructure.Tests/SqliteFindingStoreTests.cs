using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public class SqliteFindingStoreTests : IDisposable
{
    private static readonly PrKey Key = new("org", "proj", "repo", 7);
    private readonly string _ConnectionString;
    private readonly string _DbPath;
    private readonly SqliteFindingStore _Store;

    public SqliteFindingStoreTests()
    {
        _DbPath = Path.Combine(Path.GetTempPath(), "reviewforge-store-" + Guid.NewGuid().ToString("N") + ".db");
        _ConnectionString = $"Data Source={_DbPath};Pooling=False";
        new SqliteDatabaseInitializer(_ConnectionString).InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        _Store = new SqliteFindingStore(_ConnectionString);
    }

    public void Dispose()
    {
        foreach (var suffix in new[] {"", "-wal", "-shm"})
        {
            if (File.Exists(_DbPath + suffix))
            {
                File.Delete(_DbPath + suffix);
            }
        }
    }

    [Fact]
    public async Task Verifier_abstention_explanation_survives_reopen()
    {
        var observation = FindingObservation.Create(new RichFinding
        {
            RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key",
        }) with
        {
            Validation = FindingValidationStatus.Accepted, VerificationReason = "insufficient-context",
            VerificationExplanation = "Caller code is unavailable.", VerificationProvenance = "lightweight-verifier/fast",
        };
        var run = Run("head", DateTimeOffset.UtcNow) with { Pipeline = "ReviewDraft", FindingObservations = [observation] };
        await _Store.SaveRunAsync(run, TestContext.Current.CancellationToken);

        var reopened = new SqliteFindingStore(_ConnectionString);
        var saved = (await reopened.GetRunAsync(run.Id, TestContext.Current.CancellationToken))!;

        Assert.Equal(observation, Assert.Single(saved.FindingObservations!));
    }

    [Fact]
    public async Task Diagnostics_reopen_and_journal_only_update_preserve_publication()
    {
        var observation = FindingObservation.Create(new RichFinding {
            RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" });
        var run = Run("head", DateTimeOffset.UtcNow, true, "key") with { FindingObservations = [observation] };
        await _Store.SaveRunAsync(run, TestContext.Current.CancellationToken);
        Assert.Null((await _Store.GetRunAsync(run.Id, TestContext.Current.CancellationToken))!.Diagnostics);
        using var ctx = new ReviewContext(Key, run.StartedAt, run.Id);
        var snapshot = ctx.SnapshotDiagnostics();
        await _Store.RecordFindingPublicationAsync(run.Id, "key", 42, true, TestContext.Current.CancellationToken);
        await _Store.UpdateRunDiagnosticsAsync(Guid.NewGuid(), snapshot, TestContext.Current.CancellationToken);
        await _Store.UpdateRunDiagnosticsAsync(run.Id, snapshot, TestContext.Current.CancellationToken);
        await _Store.SaveRunAsync(run with { Findings = [], FindingObservations = null }, TestContext.Current.CancellationToken);
        var reopened = new SqliteFindingStore(_ConnectionString);
        var saved = (await reopened.GetRunAsync(run.Id, TestContext.Current.CancellationToken))!;
        Assert.NotNull(saved.Diagnostics);
        Assert.True(saved.Success);
        Assert.Equal(42, Assert.Single(saved.Findings).ThreadId);
        Assert.True(saved.Findings[0].Published);
        Assert.True(Assert.Single(saved.FindingObservations!).NewlyPosted);
    }

    private static ReviewRun Run(string head, DateTimeOffset completed, bool success = true, params string[] keys)
        => RunFor(Key, head, completed, success, keys);

    private static ReviewRun RunFor(PrKey pr, string head, DateTimeOffset completed, bool success = true,
        params string[] keys)
        => new(Guid.NewGuid(), pr, head, ReviewKind.Full, completed.AddMinutes(-5), completed, success,
            [.. keys.Select(k => new StoredFinding(k, "rule", "high", "title", "f.cs", 1, null))]);

    private async Task SeedLegacyPushedFixesAsync(
        PrKey pr, Guid runId, IReadOnlyList<PushedFix> fixes, CancellationToken ct)
    {
        await using var db = SqliteDatabaseInitializer.CreateContext(_ConnectionString);
        foreach (var fix in fixes)
        {
            db.PushedFixes.Add(new PushedFixEntity
            {
                RunId = runId,
                Org = pr.Org,
                Project = pr.Project,
                RepositoryId = pr.RepositoryId,
                PrId = pr.PrId,
                DedupeKey = fix.DedupeKey,
                CommitSha = fix.CommitSha,
                CommitSubject = fix.CommitSubject,
                ThreadId = fix.ThreadId,
                Pushed = fix.Pushed,
                AiDrafted = fix.AiDrafted,
                ReplyPosted = fix.ReplyPosted,
                CreatedAt = fix.CreatedAt,
            });
        }

        await db.SaveChangesAsync(ct);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Candidate_snapshots_finalize_independently_of_identity_rows_and_survive_reopen(bool sqlite)
    {
        IFindingStore store = sqlite ? _Store : new FakeFindingStore();
        var ct = TestContext.Current.CancellationToken;
        var run = Run("head", DateTimeOffset.UtcNow, true, "carried") with { FindingObservations = [] };
        await store.SaveRunAsync(run with { CompletedAt = null, Success = false }, ct);
        var rejected = FindingObservation.Create(new RichFinding
        {
            RuleId = "rule", Severity = "high", Category = "bug", Title = "rejected",
            Description = "full rejected claim", DedupeKey = "rejected",
        }) with { Validation = FindingValidationStatus.Rejected, ValidationReason = "no-anchor" };
        await store.SaveRunAsync(run with { Success = false, FindingObservations = [rejected] }, ct);
        if (sqlite) store = new SqliteFindingStore(_ConnectionString);
        var loaded = (await store.GetRunAsync(run.Id, ct))!;
        Assert.Equal(rejected, Assert.Single(loaded.FindingObservations!));
        Assert.Equal(rejected, Assert.Single((await store.GetRecentRunsAsync(Key, 1, ct))[0].FindingObservations!));
        // Shell reapers and older callers do not know about observations.
        await store.SaveRunAsync(loaded with { FindingObservations = null }, ct);
        Assert.Equal(rejected, Assert.Single((await store.GetRunAsync(run.Id, ct))!.FindingObservations!));
        Assert.Equal(1, FindingObservationCounts.From(loaded.FindingObservations!).Rejected);
        Assert.DoesNotContain("rejected", await store.GetKnownDedupeKeysAsync(Key, ct));
        // A successful finalization still must not turn the observation into a dedupe identity.
        await store.SaveRunAsync(loaded with { Success = true }, ct);
        Assert.Equal(["carried"], await store.GetKnownDedupeKeysAsync(Key, ct));
        Assert.Null((await store.GetRunAsync((await SaveLegacy()).Id, ct))!.FindingObservations);

        async Task<ReviewRun> SaveLegacy()
        {
            var legacy = Run("legacy", DateTimeOffset.UtcNow.AddMinutes(-1));
            await store.SaveRunAsync(legacy, ct);
            return legacy;
        }
    }

    [Theory]
    [InlineData(FindingVerificationStatus.Confirmed, "short reason")]
    [InlineData(FindingVerificationStatus.Rejected, "short reason")]
    [InlineData(FindingVerificationStatus.Unverified, "short reason")]
    [InlineData(FindingVerificationStatus.Unverified, "insufficient-context")]
    [InlineData(FindingVerificationStatus.Unverified, "context-unavailable")]
    [InlineData(FindingVerificationStatus.Unverified, "prompt-budget")]
    [InlineData(FindingVerificationStatus.Deterministic, "short reason")]
    [InlineData(FindingVerificationStatus.Failed, "short reason")]
    public async Task Observation_verification_and_complete_payload_roundtrip(FindingVerificationStatus status, string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        var observation = FindingObservation.Create(new RichFinding
        {
            RuleId = "rule", Severity = "high", Category = "bug", Title = "candidate", Description = "claim",
            DedupeKey = "candidate", Anchor = new("file.cs", 2, 3), Snippet = "full snippet", Suggestion = "replacement",
        }) with
        {
            Validation = FindingValidationStatus.Accepted, ValidationReason = "anchor-in-diff",
            Verification = status, VerificationReason = reason, VerificationProvenance = "test-verifier",
            NewlyPosted = true,
        };
        var run = Run("head", DateTimeOffset.UtcNow) with { FindingObservations = [observation] };
        await _Store.SaveRunAsync(run, ct);
        var loaded = (await new SqliteFindingStore(_ConnectionString).GetRunAsync(run.Id, ct))!;
        Assert.Equal(observation, Assert.Single(loaded.FindingObservations!));
        Assert.Empty(await _Store.GetKnownDedupeKeysAsync(Key, ct));
    }

    [Fact]
    public async Task Null_observations_roundtrip_without_inventing_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var legacy = Run("head", DateTimeOffset.UtcNow);
        await _Store.SaveRunAsync(legacy, ct);
        var reopened = new SqliteFindingStore(_ConnectionString);
        Assert.Null((await reopened.GetRunAsync(legacy.Id, ct))!.FindingObservations);
        var observed = legacy with { FindingObservations = [] };
        await reopened.SaveRunAsync(observed, ct);
        Assert.Empty((await new SqliteFindingStore(_ConnectionString).GetRunAsync(legacy.Id, ct))!.FindingObservations!);
    }

    [Fact]
    public async Task Dashboard_summaries_select_success_behind_failures_exclude_live_ids_and_count_without_audit()
    {
        var ct = TestContext.Current.CancellationToken;
        var start = DateTimeOffset.UtcNow;
        var success = Run("head", start, true, "carry-forward", "new", "thread-123");
        await _Store.SaveRunAsync(success, ct);
        for (var i = 1; i <= 25; i++)
            await _Store.SaveRunAsync(Run("head", start.AddMinutes(i), false), ct);
        var live = Run("head", start.AddHours(1));
        await _Store.SaveRunAsync(live, ct);
        var shell = Run("old", start) with { CompletedAt = null, Success = false, Pipeline = "Resolve" };
        await _Store.SaveRunAsync(shell, ct);
        await _Store.SaveRunAsync(Run("head", start.AddHours(2)) with { Pipeline = "ReviewDraft" }, ct);
        var summaries = await _Store.GetRunSummariesAsync([new(Key, "head")], [live.Id], [live.Id], ct);
        Assert.Equal(4, summaries.Count);
        Assert.Equal(2, Assert.Single(summaries, s => s.RunId == success.Id).ReviewFindings);
        Assert.Contains(summaries, s => s.RunId == shell.Id && s.CompletedAt == null);
        Assert.Contains(summaries, s => s.RunId == live.Id);
        Assert.Contains(summaries, s => !s.Success && s.HeadSha == "head");
        Assert.Empty(await _Store.GetRunSummariesAsync([], [], [], ct));
    }

    [Fact]
    public async Task Fake_dashboard_summaries_bound_deep_history_like_the_sql_adapter()
    {
        var store = new FakeFindingStore();
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i < 1000; i++) store.Runs.Add(Run("head", start.AddMinutes(i)));
        var summaries = await store.GetRunSummariesAsync([new(Key, "head")], [], [], TestContext.Current.CancellationToken);
        Assert.Single(summaries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observations_are_excluded_from_ranking_but_only_selected_details_are_counted(bool sqlite)
    {
        IFindingStore store = sqlite ? _Store : new FakeFindingStore();
        var ct = TestContext.Current.CancellationToken;
        var start = DateTimeOffset.UtcNow;
        var realSuccess = Run("head", start, true, "real");
        await store.SaveRunAsync(realSuccess, ct);
        var observations = new List<Guid>();
        for (var i = 1; i <= 150; i++)
        {
            var corrected = Run("head", start.AddMinutes(i), true, "superseded");
            observations.Add(corrected.Id);
            await store.SaveRunAsync(corrected, ct);
        }
        var otherHead = Run("old", start.AddHours(4), true, "old");
        await store.SaveRunAsync(otherHead, ct);
        var summaries = await store.GetRunSummariesAsync([new(Key, "head")], observations, [observations[^1]], ct);
        Assert.Equal(3, summaries.Count);
        Assert.Equal(1, Assert.Single(summaries, s => s.RunId == realSuccess.Id).ReviewFindings);
        Assert.Contains(summaries, s => s.RunId == observations[^1]);
        Assert.Contains(summaries, s => s.RunId == otherHead.Id);
        Assert.DoesNotContain(summaries, s => observations.Take(149).Contains(s.RunId));
    }

    [Fact]
    public async Task Dashboard_pr_join_and_selected_run_counts_use_existing_indexes()
    {
        await using var connection = new SqliteConnection(_ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            EXPLAIN QUERY PLAN
            WITH wanted(Org,Project,RepositoryId,PrId) AS (VALUES ('org','proj','repo',7))
            SELECT r.Id, (SELECT COUNT(*) FROM Findings f WHERE f.RunId=r.Id AND substr(f.DedupeKey,1,7)!='thread-')
            FROM Runs r JOIN wanted w ON r.Org=w.Org AND r.Project=w.Project
                AND r.RepositoryId=w.RepositoryId AND r.PrId=w.PrId
            """;
        using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        var plan = new List<string>();
        while (await reader.ReadAsync(TestContext.Current.CancellationToken)) plan.Add(reader.GetString(3));
        Assert.Contains(plan, p => p.Contains("SEARCH r USING", StringComparison.Ordinal)
            && (p.Contains("IX_Runs_Org_Project_RepositoryId_PrId", StringComparison.Ordinal)
                || p.Contains("IX_Runs_PrHistoryTicks", StringComparison.Ordinal)));
        Assert.Contains(plan, p => p.Contains("SEARCH f USING INDEX IX_Findings_RunId", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dashboard_summaries_chunk_large_inventory_and_match_full_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        var heads = Enumerable.Range(1, 501).Select(i => new CurrentHeadQuery(Key with { PrId = i }, "head")).ToArray();
        foreach (var head in heads)
            await _Store.SaveRunAsync(Run("head", DateTimeOffset.UtcNow) with { Pr = head.Pr }, ct);
        await _Store.SaveRunAsync(Run("head", DateTimeOffset.UtcNow) with { Pr = Key with { Org = "another" } }, ct);
        var result = await _Store.GetRunSummariesAsync(heads, [], [], ct);
        Assert.Equal(501, result.Count);
        Assert.All(result, r => Assert.Equal("org", r.Pr.Org));
    }

    [Fact]
    public async Task Publication_and_new_post_attribution_commit_or_rollback_together()
    {
        var ct = TestContext.Current.CancellationToken;
        var finding = new RichFinding { RuleId = "r", Title = "finding", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" };
        var run = Run("head", DateTimeOffset.UtcNow, true, "key") with { FindingObservations = [FindingObservation.Create(finding)] };
        await _Store.SaveRunAsync(run, ct);
        await using (var connection = new SqliteConnection(_ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailPublicationAudit BEFORE UPDATE OF FindingObservationsJson ON Runs BEGIN SELECT RAISE(ABORT,'audit unavailable'); END;";
            await command.ExecuteNonQueryAsync(ct);
        }
        await Assert.ThrowsAsync<DbUpdateException>(() => _Store.RecordFindingPublicationAsync(run.Id, "key", 123, true, ct));
        var unchanged = (await _Store.GetRunAsync(run.Id, ct))!;
        Assert.False(unchanged.Findings[0].Published);
        Assert.Null(unchanged.Findings[0].ThreadId);
        Assert.False(Assert.Single(unchanged.FindingObservations!).NewlyPosted);
        await using (var connection = new SqliteConnection(_ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "DROP TRIGGER FailPublicationAudit";
            await command.ExecuteNonQueryAsync(ct);
        }
        await _Store.RecordFindingPublicationAsync(run.Id, "key", 123, true, ct);
        var posted = (await _Store.GetRunAsync(run.Id, ct))!;
        Assert.True(posted.Findings[0].Published);
        Assert.Equal(123, posted.Findings[0].ThreadId);
        Assert.True(Assert.Single(posted.FindingObservations!).NewlyPosted);
        await _Store.RecordFindingPublicationAsync(run.Id, "key", 123, false, ct);
        Assert.True(Assert.Single((await _Store.GetRunAsync(run.Id, ct))!.FindingObservations!).NewlyPosted);
    }

    [Fact]
    public async Task Ping_succeeds_against_real_store()
    {
        await _Store.PingAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Initializer_surfaces_the_open_failure_for_an_unwritable_store_path()
    {
        var missingDir = Path.Combine(Path.GetTempPath(), "rf-missing-" + Guid.NewGuid().ToString("N"));

        // Schema ensure opens the connection eagerly: an unopenable path fails fast at
        // construction (visible at startup via StoreHealthCheck) instead of first use.
        await Assert.ThrowsAsync<SqliteException>(() => new SqliteDatabaseInitializer($"Data Source={Path.Combine(missingDir, "x.db")};Pooling=False")
            .InitializeAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Empty_store_returns_null_and_no_keys()
    {
        Assert.Null(await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None));
        Assert.Empty(await _Store.GetKnownDedupeKeysAsync(Key, CancellationToken.None));
        Assert.Empty(await _Store.GetRecentRunsAsync(Key, 10, CancellationToken.None));
    }

    [Fact]
    public async Task Store_enables_wal_journal_mode()
    {
        await _Store.SaveRunAsync(Run("h", DateTimeOffset.UtcNow), CancellationToken.None);

        await using var connection = new SqliteConnection(_ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = new SqliteCommand("PRAGMA journal_mode", connection);
        Assert.Equal("wal", Assert.IsType<string>(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Wal_mode_applies_synchronous_normal_to_store_connections()
    {
        await _Store.SaveRunAsync(Run("h", DateTimeOffset.UtcNow), CancellationToken.None);

        // synchronous is a per-connection pragma — unlike journal_mode it is NOT persisted
        // in the file, so a raw connection shows the SQLite default (FULL=2). The contract
        // is that connections going through the store's interceptor carry NORMAL(1).
        await using var connection = new SqliteConnection(_ConnectionString);
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        new SqliteConnectionPragmasInterceptor(journalMode: StoreJournalMode.Wal).ApplyPragmas(connection);
        await using var command = new SqliteCommand("PRAGMA synchronous", connection);
        Assert.Equal(1L, Assert.IsType<long>(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Wal_mode_allows_readers_during_an_open_writer_transaction()
    {
        await _Store.SaveRunAsync(Run("h", DateTimeOffset.UtcNow), CancellationToken.None);

        await using var writer = new SqliteConnection(_ConnectionString);
        await using var reader = new SqliteConnection(_ConnectionString);
        await writer.OpenAsync(TestContext.Current.CancellationToken);
        await reader.OpenAsync(TestContext.Current.CancellationToken);
        var pragmas = new SqliteConnectionPragmasInterceptor();
        pragmas.ApplyPragmas(writer);
        pragmas.ApplyPragmas(reader);

        // WAL: a reader must not block while another connection holds an open write
        // transaction. In rollback-journal mode this read would wait (or SQLITE_BUSY).
        await using (var transaction = writer.BeginTransaction())
        {
            await using (var write = new SqliteCommand(
                             "INSERT INTO Runs (Id, Org, Project, RepositoryId, PrId, HeadSha, Kind, Pipeline, StartedAt, StartedAtUtcTicks, Success) " +
                             "VALUES ($id, 'o', 'p', 'r', 1, 'h', 'Full', 'Review', $started, $ticks, 1)", writer, transaction))
            {
                write.Parameters.AddWithValue("$id", Guid.NewGuid().ToString());
                var started = DateTimeOffset.UtcNow;
                write.Parameters.AddWithValue("$started", started.ToString("O"));
                write.Parameters.AddWithValue("$ticks", started.UtcTicks);
                await write.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }

            await using var read = new SqliteCommand("SELECT COUNT(*) FROM Runs", reader);
            var count = await read.ExecuteScalarAsync(TestContext.Current.CancellationToken);
            Assert.NotNull(count); // completed without waiting for the writer
        }
    }

    [Fact]
    public async Task Delete_mode_keeps_rollback_journal_with_full_synchronous()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), "reviewforge-store-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            // Pooling=False: a pooled store connection would keep the file handle open
            // after SaveRunAsync, and the cleanup File.Delete below fails on Windows
            // (Linux unlinks open files). The class fixture uses the same setting.
            await new SqliteDatabaseInitializer($"Data Source={dbPath};Pooling=False", StoreJournalMode.Delete)
                .InitializeAsync(TestContext.Current.CancellationToken);
            var store = new SqliteFindingStore($"Data Source={dbPath};Pooling=False", StoreJournalMode.Delete);
            await store.SaveRunAsync(Run("h", DateTimeOffset.UtcNow), CancellationToken.None);

            await using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await connection.OpenAsync(TestContext.Current.CancellationToken);
                await using (var journal = new SqliteCommand("PRAGMA journal_mode", connection))
                {
                    Assert.Equal("delete", Assert.IsType<string>(await journal.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
                }

                await using (var synchronous = new SqliteCommand("PRAGMA synchronous", connection))
                {
                    Assert.Equal(2L, Assert.IsType<long>(await synchronous.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
                }

                await connection.CloseAsync();
            }
        }
        finally
        {
            foreach (var suffix in new[] {"", "-wal", "-shm", "-journal"})
            {
                if (File.Exists(dbPath + suffix))
                {
                    File.Delete(dbPath + suffix);
                }
            }
        }
    }

    [Fact]
    public async Task Interceptor_sets_busy_timeout_on_connection()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        new SqliteConnectionPragmasInterceptor().ApplyPragmas(connection);

        await using var command = new SqliteCommand("PRAGMA busy_timeout", connection);
        Assert.Equal(5000L, Assert.IsType<long>(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Parallel_saves_from_two_stores_do_not_fail()
    {
        var second = new SqliteFindingStore(_ConnectionString);
        var t0 = DateTimeOffset.UtcNow;

        var saves = Enumerable.Range(0, 20).Select(i =>
            (i % 2 == 0 ? _Store : second).SaveRunAsync(Run($"head-{i}", t0.AddSeconds(i)), CancellationToken.None));
        await Task.WhenAll(saves);

        Assert.NotNull(await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None));
    }

    [Fact]
    public async Task GetRunAsync_round_trips_a_completed_run_by_id()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.FollowUp, t0.AddMinutes(-5), t0, true,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, 42)]);

        await _Store.SaveRunAsync(run, CancellationToken.None);

        var loaded = await _Store.GetRunAsync(run.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(run.Id, loaded.Id);
        Assert.Equal(Key, loaded.Pr);
        Assert.Equal("head", loaded.HeadSha);
        Assert.Equal(ReviewKind.FollowUp, loaded.Kind);
        Assert.Equal(t0.AddMinutes(-5), loaded.StartedAt);
        Assert.Equal(t0, loaded.CompletedAt);
        Assert.True(loaded.Success);
        var finding = Assert.Single(loaded.Findings);
        Assert.Equal("k1", finding.DedupeKey);
        Assert.Equal(42, finding.ThreadId);
    }

    [Fact]
    public async Task Ordinary_publication_audit_survives_finalize_and_legacy_rows_remain_readable()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, now, null, false,
            [new StoredFinding("posted", "rule", "high", "title", "f.cs", 2, null,
                 AppliedFixJson: "{\"fix\":true}", FindingJson: "{\"description\":\"full finding\"}"),
             new StoredFinding("legacy", "rule", "low", "old title", null, null, 99)]);
        await _Store.SaveRunAsync(run, CancellationToken.None);
        await _Store.MarkFindingPublishedAsync(run.Id, "posted", 123, CancellationToken.None);
        await _Store.MarkFindingPublishedAsync(run.Id, "posted", null, CancellationToken.None);
        await _Store.SaveRunAsync(run with {CompletedAt = now.AddMinutes(1), Success = true}, CancellationToken.None);

        var loaded = (await _Store.GetRunAsync(run.Id, CancellationToken.None))!;
        var posted = loaded.Findings.Single(f => f.DedupeKey == "posted");
        Assert.True(posted.Published);
        Assert.Equal(123, posted.ThreadId);
        Assert.Equal(run.Findings[0].FindingJson, posted.FindingJson);
        Assert.Equal(run.Findings[0].AppliedFixJson, posted.AppliedFixJson);
        var legacy = loaded.Findings.Single(f => f.DedupeKey == "legacy");
        Assert.False(legacy.Published); // Unknown publication state is not evidence it was never posted.
        Assert.Equal(99, legacy.ThreadId);
        Assert.Null(legacy.FindingJson);
        var prior = (await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None))!;
        Assert.Equal(posted, prior.Findings!.Single(f => f.DedupeKey == "posted"));
        var recent = Assert.Single(await _Store.GetRecentRunsAsync(Key, 1, CancellationToken.None));
        Assert.Equal(posted, recent.Findings.Single(f => f.DedupeKey == "posted"));
    }

    [Fact]
    public async Task Draft_finding_payload_and_publish_state_survive_store_round_trip()
    {
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), Key, "draft-head", ReviewKind.Full,
            now.AddMinutes(-1), now, true,
            [
                new StoredFinding("draft-key", "rule", "high", "title", "f.cs", 2, null,
                    FindingJson: "{\"description\":\"full finding\"}")
            ],
            Pipeline: nameof(RunKind.ReviewDraft));
        await _Store.SaveRunAsync(run, CancellationToken.None);

        await _Store.MarkFindingPublishedAsync(run.Id, "draft-key", 123, CancellationToken.None);
        var loaded = await _Store.GetRunAsync(run.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(nameof(RunKind.ReviewDraft), loaded.Pipeline);
        var finding = Assert.Single(loaded.Findings);
        Assert.Equal("{\"description\":\"full finding\"}", finding.FindingJson);
        Assert.True(finding.Published);
        Assert.Equal(123, finding.ThreadId);
    }

    [Fact]
    public async Task GetRunAsync_returns_null_for_unknown_run_id()
        => Assert.Null(await _Store.GetRunAsync(Guid.NewGuid(), CancellationToken.None));

    [Fact]
    public async Task GetRunAsync_returns_unfinalized_shell_runs_too()
    {
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full,
            DateTimeOffset.UtcNow, CompletedAt: null, Success: false, []);

        await _Store.SaveRunAsync(run, CancellationToken.None);

        var loaded = await _Store.GetRunAsync(run.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Null(loaded.CompletedAt); // still running: visible, not completed
    }

    [Fact]
    public async Task Save_and_read_back_latest_completed_run()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        await _Store.SaveRunAsync(Run("old-head", t0, keys: ["k1"]), CancellationToken.None);
        await _Store.SaveRunAsync(Run("new-head", t0.AddHours(1), keys: ["k2"]), CancellationToken.None);
        await _Store.SaveRunAsync(Run("failed-head", t0.AddHours(2), success: false), CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);

        Assert.NotNull(last);
        Assert.Equal("new-head", last.HeadSha); // failed run ignored
        Assert.Equal(["k2"], last.FindingKeys);
    }

    [Fact]
    public async Task GetLastCompletedRun_returns_finding_rows()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, t0.AddMinutes(-5), t0, true,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, 42)]);

        await _Store.SaveRunAsync(run, CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);

        Assert.NotNull(last);
        Assert.Equal(["k1"], last.FindingKeys);
        var finding = Assert.Single(last.Findings!);
        Assert.Equal("k1", finding.DedupeKey);
        Assert.Equal("rule", finding.RuleId);
        Assert.Equal("high", finding.Severity);
        Assert.Equal("title", finding.Title);
        Assert.Equal("f.cs", finding.FilePath);
        Assert.Equal(1, finding.Line);
        Assert.Equal(42, finding.ThreadId);
    }

    [Fact]
    public async Task BeginRun_shell_is_invisible_to_GetLastCompletedRun()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var shellId = Guid.NewGuid();

        await _Store.SaveRunAsync(new ReviewRun(shellId, Key, "head", ReviewKind.Full, t0, null, false,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, null)]), CancellationToken.None);

        Assert.Null(await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None));

        // Backfill the thread id while the run is still in-flight.
        await _Store.SetThreadIdAsync(shellId, "k1", 42, CancellationToken.None);

        await _Store.SaveRunAsync(new ReviewRun(shellId, Key, "head", ReviewKind.Full, t0, t0.AddMinutes(5), true,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, null)]), CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.NotNull(last);
        Assert.Equal("head", last.HeadSha);
        Assert.Equal(["k1"], last.FindingKeys);
        Assert.Equal(42, Assert.Single(last.Findings!).ThreadId); // backfill preserved through finalize
    }

    [Fact]
    public async Task SaveRun_finalize_merges_without_losing_thread_ids()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var runId = Guid.NewGuid();

        await _Store.SaveRunAsync(new ReviewRun(runId, Key, "head", ReviewKind.Full, t0, null, false,
        [
            new StoredFinding("k1", "r", "high", "t1", "f.cs", 1, null),
            new StoredFinding("k2", "r", "high", "t2", "f.cs", 2, null),
        ]), CancellationToken.None);

        await _Store.SetThreadIdAsync(runId, "k1", 1000, CancellationToken.None);

        await _Store.SaveRunAsync(new ReviewRun(runId, Key, "head", ReviewKind.Full, t0, t0.AddMinutes(5), true,
        [
            new StoredFinding("k1", "r", "high", "t1", "f.cs", 1, null),
            new StoredFinding("k2", "r", "high", "t2", "f.cs", 2, null),
        ]), CancellationToken.None);

        await using (var db = new FindingStoreDbContext(
                         new DbContextOptionsBuilder<FindingStoreDbContext>()
                             .UseSqlite(_ConnectionString).Options))
        {
            var runs = await db.Runs.Include(r => r.Findings).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
            var run = Assert.Single(runs);
            Assert.True(run.Success);
            Assert.NotNull(run.CompletedAt);
            Assert.Equal(2, run.Findings.Count);
            Assert.Equal(1000, run.Findings.Single(f => f.DedupeKey == "k1").ThreadId);
            Assert.Null(run.Findings.Single(f => f.DedupeKey == "k2").ThreadId);
        }
    }

    [Fact]
    public async Task SaveRun_finalize_merges_new_findings()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var runId = Guid.NewGuid();

        await _Store.SaveRunAsync(new ReviewRun(runId, Key, "head", ReviewKind.Full, t0, null, false,
            [new StoredFinding("k1", "r", "high", "t1", "f.cs", 1, null)]), CancellationToken.None);

        // Finalize introduces a finding the shell did not have; it must be merged.
        await _Store.SaveRunAsync(new ReviewRun(runId, Key, "head", ReviewKind.Full, t0, t0.AddMinutes(5), true,
        [
            new StoredFinding("k1", "r", "high", "t1", "f.cs", 1, null),
            new StoredFinding("k2", "r", "high", "t2", "f.cs", 2, null),
        ]), CancellationToken.None);

        await using (var db = new FindingStoreDbContext(
                         new DbContextOptionsBuilder<FindingStoreDbContext>()
                             .UseSqlite(_ConnectionString).Options))
        {
            var run = Assert.Single(await db.Runs.Include(r => r.Findings).ToListAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(2, run.Findings.Count);
            Assert.Contains(run.Findings, f => f.DedupeKey == "k1");
            Assert.Contains(run.Findings, f => f.DedupeKey == "k2");
        }
    }

    [Fact]
    public async Task GetRecentRuns_returns_newest_first_across_outcomes()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h1", ReviewKind.Full, t0, t0.AddMinutes(5), false, []), CancellationToken.None);
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h2", ReviewKind.Full, t0.AddMinutes(10), t0.AddMinutes(15), true, []), CancellationToken.None);

        var runs = await _Store.GetRecentRunsAsync(Key, 10, CancellationToken.None);

        Assert.Equal(2, runs.Count);
        Assert.True(runs[0].Success);
        Assert.Equal("h2", runs[0].HeadSha);
        Assert.False(runs[1].Success);
        Assert.Equal("h1", runs[1].HeadSha);
    }

    [Fact]
    public async Task Known_keys_are_distinct_across_runs_and_scoped_to_pr()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        await _Store.SaveRunAsync(Run("h1", t0, keys: ["k1", "k2"]), CancellationToken.None);
        await _Store.SaveRunAsync(Run("h2", t0.AddHours(1), keys: ["k2", "k3"]), CancellationToken.None);

        var otherPr = Key with {PrId = 99};
        await _Store.SaveRunAsync(
            new ReviewRun(Guid.NewGuid(), otherPr, "hx", ReviewKind.Full, t0, t0, true,
                [new StoredFinding("other", "r", "s", "t", null, null, null)]),
            CancellationToken.None);

        var keys = await _Store.GetKnownDedupeKeysAsync(Key, CancellationToken.None);
        Assert.Equal(["k1", "k2", "k3"], keys.Order());

        var otherKeys = await _Store.GetKnownDedupeKeysAsync(otherPr, CancellationToken.None);
        Assert.Equal(["other"], otherKeys);
    }

    [Fact]
    public async Task GetStaleShells_returns_only_old_uncompleted_runs_across_prs()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var cutoff = t0.AddMinutes(30);
        // Stale shell (old, uncompleted) — must be returned.
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h1", ReviewKind.Full, t0, null, false, []), CancellationToken.None);
        // Recent shell (started after the cutoff — still inside the stages 75→100 window) — must NOT be returned.
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h2", ReviewKind.Full, cutoff.AddMinutes(1), null, false, []), CancellationToken.None);
        // Completed run, even an old one — must NOT be returned.
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h3", ReviewKind.Full, t0, t0.AddMinutes(4), false, []), CancellationToken.None);
        // Stale shell on another PR — must be returned (reaper scans all PRs).
        var otherPr = Key with {PrId = 99};
        var otherShell = new ReviewRun(Guid.NewGuid(), otherPr, "h4", ReviewKind.Full, t0, null, false, []);
        await _Store.SaveRunAsync(otherShell, CancellationToken.None);

        var shells = await _Store.GetStaleShellsAsync(cutoff, CancellationToken.None);

        Assert.Equal(2, shells.Count);
        Assert.Contains(shells, r => r.HeadSha == "h1");
        Assert.Contains(shells, r => r.Id == otherShell.Id && r.Pr == otherPr);
        Assert.DoesNotContain(shells, r => r.HeadSha is "h2" or "h3");
        Assert.All(shells, r => Assert.Null(r.CompletedAt));
    }

    [Fact]
    public async Task SetThreadId_backfills_finding()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var run = Run("h", t0, keys: ["k1"]);
        await _Store.SaveRunAsync(run, CancellationToken.None);

        await _Store.SetThreadIdAsync(run.Id, "k1", 1234, CancellationToken.None);

        // Read back through a fresh context to prove persistence.
        await using (var db = new FindingStoreDbContext(
                         new DbContextOptionsBuilder<FindingStoreDbContext>()
                             .UseSqlite(_ConnectionString).Options))
        {
            var entity = Assert.Single(db.Findings);
            Assert.Equal(1234, entity.ThreadId);
            Assert.Equal("f.cs", entity.FilePath);
            Assert.Equal(1, entity.Line);
            Assert.Equal("rule", entity.RuleId);
            Assert.Equal("high", entity.Severity);
            Assert.Equal("title", entity.Title);
            Assert.Equal(run.Id, entity.RunId);
            Assert.True(entity.Id > 0);
        }

        var verify = new SqliteFindingStore(_ConnectionString);
        var last = await verify.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.Equal(["k1"], last!.FindingKeys);
    }

    [Fact]
    public async Task Save_and_read_round_trips_last_observed_comment_at()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        var watermark = t0.AddMinutes(3);
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full, t0.AddMinutes(-5), t0, true,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, null)],
            LastObservedCommentAt: watermark);

        await _Store.SaveRunAsync(run, CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.Equal(watermark, last!.LastObservedCommentAt);
        Assert.Equal(["k1"], last.FindingKeys);
    }

    [Fact]
    public async Task Pushed_fixes_confirm_then_round_trip_and_mark_replied()
    {
        var now = DateTimeOffset.UtcNow;
        var run = Run("head", now);
        await _Store.SaveRunAsync(run, CancellationToken.None);
        await SeedLegacyPushedFixesAsync(
            Key, run.Id,
            [new PushedFix(0, run.Id, "k1", "abcdef123456", "fix(src): change", 42, Pushed: false, AiDrafted: false, ReplyPosted: false, now)],
            CancellationToken.None);

        // Push-intent rows are invisible to replies but available to remote-evidence recovery.
        Assert.Empty(await _Store.GetUnrepliedPushedFixesAsync(Key, CancellationToken.None));
        var intents = await new SqliteFindingStore(_ConnectionString).GetUnconfirmedPushedFixesAsync(Key, CancellationToken.None);
        var intent = Assert.Single(intents);
        Assert.Equal(run.Id, intent.RunId);
        Assert.Equal("abcdef123456", intent.CommitSha);
        Assert.False(intent.Pushed);
        Assert.Empty(await _Store.GetUnconfirmedPushedFixesAsync(Key with { PrId = 99 }, CancellationToken.None));

        await _Store.ConfirmPushedFixesAsync(Key, run.Id, CancellationToken.None);
        Assert.Empty(await _Store.GetUnconfirmedPushedFixesAsync(Key, CancellationToken.None));

        var saved = Assert.Single(await _Store.GetUnrepliedPushedFixesAsync(Key, CancellationToken.None));
        Assert.True(saved.Id > 0);
        Assert.Equal(run.Id, saved.RunId);
        Assert.Equal("k1", saved.DedupeKey);
        Assert.Equal("abcdef123456", saved.CommitSha);
        Assert.Equal(42, saved.ThreadId);
        Assert.True(saved.Pushed);
        Assert.False(saved.ReplyPosted);

        await _Store.MarkPushedFixRepliedAsync(saved.Id, CancellationToken.None);

        Assert.Empty(await _Store.GetUnrepliedPushedFixesAsync(Key, CancellationToken.None));
    }

    [Fact]
    public async Task Pending_push_worklist_paginates_only_prs_with_unconfirmed_or_unreplied_rows()
    {
        var now = DateTimeOffset.UtcNow;
        var pendingIntent = Key with {PrId = 1};
        var completed = Key with {PrId = 2};
        var pendingReply = Key with {PrId = 3};
        var intentRun = RunFor(pendingIntent, "head-1", now);
        var completedRun = RunFor(completed, "head-2", now);
        var replyRun = RunFor(pendingReply, "head-3", now);
        foreach (var run in new[] {intentRun, completedRun, replyRun})
            await _Store.SaveRunAsync(run, CancellationToken.None);
        foreach (var (pr, run) in new[] {(pendingIntent, intentRun), (completed, completedRun), (pendingReply, replyRun)})
            await SeedLegacyPushedFixesAsync(pr, run.Id,
                [new(0, run.Id, "k1", "sha", "fix: repair", 7, false, false, false, now)], CancellationToken.None);

        await _Store.ConfirmPushedFixesAsync(completed, completedRun.Id, CancellationToken.None);
        var completedRow = Assert.Single(await _Store.GetUnrepliedPushedFixesAsync(completed, CancellationToken.None));
        await _Store.MarkPushedFixRepliedAsync(completedRow.Id, CancellationToken.None);
        await _Store.ConfirmPushedFixesAsync(pendingReply, replyRun.Id, CancellationToken.None);

        var firstPage = await _Store.GetPendingPushedFixPrsAsync(after: null, limit: 1, CancellationToken.None);
        var secondPage = await _Store.GetPendingPushedFixPrsAsync(firstPage[0], limit: 1, CancellationToken.None);
        var exhausted = await _Store.GetPendingPushedFixPrsAsync(secondPage[0], limit: 1, CancellationToken.None);

        Assert.Equal(pendingIntent, Assert.Single(firstPage));
        Assert.Equal(pendingReply, Assert.Single(secondPage));
        Assert.Empty(exhausted);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _Store.GetPendingPushedFixPrsAsync(after: null, limit: 0, ct: CancellationToken.None));
    }

    [Fact]
    public async Task Prune_deletes_pushed_fixes_with_their_run()
    {
        var now = DateTimeOffset.UtcNow;
        var oldRun = Run("old", now.AddDays(-10), success: false, "old-key");
        var latestRun = Run("latest", now, success: true, "latest-key");
        await _Store.SaveRunAsync(oldRun, CancellationToken.None);
        await _Store.SaveRunAsync(latestRun, CancellationToken.None);
        await SeedLegacyPushedFixesAsync(
            Key, oldRun.Id,
            [new PushedFix(0, oldRun.Id, "old-key", "deadbeef", "fix: old", null, false, false, false, now.AddDays(-10))],
            CancellationToken.None);

        var pruned = await _Store.PruneAsync(now.AddDays(-1), minRunsPerPr: 1, CancellationToken.None);

        Assert.Equal(1, pruned);
        Assert.Empty(await _Store.GetUnrepliedPushedFixesAsync(Key, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prune_retains_unconfirmed_resolve_evidence_until_explicit_disposition(bool fake)
    {
        IFindingStore store = fake ? new FakeFindingStore() : _Store;
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var uncertain = Run("uncertain", now.AddDays(-40), success: false, "intent-key");
        var ordinary = Run("ordinary", now.AddDays(-39), success: false, "ordinary-key");
        var latest = Run("latest", now, success: true, "latest-key");
        await store.SaveRunAsync(uncertain, ct);
        await store.SaveRunAsync(ordinary, ct);
        await store.SaveRunAsync(latest, ct);
        var intent = new ResolveAction(0, uncertain.Id, 7, TriageVerdict.Actionable,
            ResolutionOutcome.PushUnconfirmed, "commit-sha", false, now.AddDays(-40));
        await store.SaveResolveActionsAsync(Key, uncertain.Id, [intent], ct);

        Assert.Equal(1, await store.PruneAsync(now.AddDays(-30), 1, ct));
        Assert.NotNull(await store.GetRunAsync(uncertain.Id, ct));
        Assert.Null(await store.GetRunAsync(ordinary.Id, ct));
        var retained = Assert.Single(await store.GetResolveActionsAsync(Key, [], ct));
        Assert.Equal(ResolutionOutcome.PushUnconfirmed, retained.Outcome);
        Assert.Equal("commit-sha", retained.CommitSha);
        Assert.Equal(0, await store.PruneAsync(now.AddDays(-30), 1, ct));

        await store.SaveResolveActionsAsync(Key, uncertain.Id, [intent with { Outcome = ResolutionOutcome.PushFailed }], ct);
        Assert.Equal(1, await store.PruneAsync(now.AddDays(-30), 1, ct));
        Assert.Null(await store.GetRunAsync(uncertain.Id, ct));
        Assert.Empty(await store.GetResolveActionsAsync(Key, [], ct));
    }

    [Fact]
    public async Task Legacy_row_without_watermark_returns_null_watermark()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 10, 0, 0, TimeSpan.Zero);
        await _Store.SaveRunAsync(new ReviewRun(
            Guid.NewGuid(), Key, "head", ReviewKind.Full, t0.AddMinutes(-5), t0, true,
            [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, null)],
            LastObservedCommentAt: null), CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);

        Assert.NotNull(last);
        Assert.Null(last.LastObservedCommentAt);
    }

    [Fact]
    public async Task PruneAsync_deletes_old_runs_keeping_min_runs_and_latest_completed()
    {
        var t0 = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        // 8 completed runs, one per day; each carries a finding row with a thread-id backfill.
        for (var i = 0; i < 8; i++)
        {
            var started = t0.AddDays(i);
            await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, $"h{i}", ReviewKind.Full,
                    started, started.AddMinutes(5), true,
                    [new StoredFinding($"k{i}", "rule", "high", "title", "f.cs", 1, 42)]),
                CancellationToken.None);
        }

        // Cutoff at day 5: days 0-4 prunable; last 3 runs (days 5-7) stay, latest completed
        // (day 7) already inside that window.
        var pruned = await _Store.PruneAsync(t0.AddDays(5), minRunsPerPr: 3, CancellationToken.None);

        Assert.Equal(5, pruned);
        var recent = await _Store.GetRecentRunsAsync(Key, 20, CancellationToken.None);
        Assert.Equal(["h7", "h6", "h5"], recent.Select(r => r.HeadSha).ToArray());
        // Finding rows of pruned runs are gone; kept rows intact (thread-id backfill preserved).
        Assert.Equal(["k5", "k6", "k7"], (await _Store.GetKnownDedupeKeysAsync(Key, CancellationToken.None)).Order().ToArray());
        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.NotNull(last);
        Assert.Equal("h7", last.HeadSha);
        Assert.Equal(42, last.Findings!.Single(f => f.DedupeKey == "k7").ThreadId);
    }

    [Fact]
    public async Task PruneAsync_never_deletes_the_latest_completed_run()
    {
        var t0 = new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
        // One old completed run, then five newer shells that never completed.
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "old-done", ReviewKind.Full,
                t0, t0.AddMinutes(5), true, [new StoredFinding("k-old", "rule", "high", "t", "f.cs", 1, null)]),
            CancellationToken.None);
        for (var i = 1; i <= 5; i++)
        {
            await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, $"shell{i}", ReviewKind.Full,
                    t0.AddDays(i), CompletedAt: null, Success: false, []),
                CancellationToken.None);
        }

        // Cutoff past everything; min-keep 2 covers only the newest shells — the old
        // completed run must survive via the latest-completed exemption.
        var pruned = await _Store.PruneAsync(t0.AddDays(10), minRunsPerPr: 2, CancellationToken.None);

        Assert.Equal(3, pruned);
        var recent = await _Store.GetRecentRunsAsync(Key, 20, CancellationToken.None);
        Assert.Equal(3, recent.Count);
        Assert.Contains(recent, r => r.HeadSha == "old-done");
        Assert.Equal(2, recent.Count(r => r.CompletedAt is null));
        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.NotNull(last);
        Assert.Equal("old-done", last.HeadSha);
        Assert.Equal(["k-old"], last.FindingKeys);
    }

    [Fact]
    public async Task GetLastCompletedRunAsync_returns_true_latest_across_50_completed_runs()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 50; i++)
        {
            var started = t0.AddMinutes(i * 10);
            await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, $"h{i}", ReviewKind.Full,
                    started, started.AddMinutes(5), i % 3 != 0, // failures sprinkled in
                    [new StoredFinding($"k{i}", "rule", "high", "title", "f.cs", 1, null)]),
                CancellationToken.None);
        }

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.NotNull(last);
        Assert.Equal("h49", last.HeadSha); // newest started; per-PR runs never overlap
        Assert.Equal(t0.AddMinutes(49 * 10).AddMinutes(5), last.CompletedAt);
        Assert.Equal(["k49"], last.FindingKeys);
    }

    [Fact]
    public async Task Reads_stay_bounded_and_correct_at_300_runs_with_40_findings_each()
    {
        var t0 = new DateTimeOffset(2026, 9, 17, 0, 0, 0, TimeSpan.Zero);
        var findings = Enumerable.Range(0, 40)
            .Select(i => new StoredFinding($"k{i}", "rule", "high", "title", "f.cs", i, null))
            .ToArray();
        for (var i = 0; i < 300; i++)
        {
            var started = t0.AddMinutes(i);
            await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, $"h{i}", ReviewKind.Full,
                    started, started.AddMinutes(1), i % 5 != 0, findings),
                CancellationToken.None);
        }

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        Assert.NotNull(last);
        Assert.Equal("h299", last.HeadSha);
        Assert.Equal(40, last.Findings!.Count);

        var recent = await _Store.GetRecentRunsAsync(Key, 10, CancellationToken.None);
        Assert.Equal(10, recent.Count);
        Assert.Equal("h299", recent[0].HeadSha);
        Assert.Equal("h290", recent[9].HeadSha);
        Assert.All(recent, r => Assert.Equal(40, r.Findings.Count));
    }

    [Fact]
    public async Task AppliedFixJson_roundtrips_with_the_finding()
    {
        var fixJson = """{"DedupeKey":"k1","Proposal":{"FilePath":"script.sh","StartLine":3,"EndLine":3,"Replacement":"echo \"$name\"","Rationale":"quote it","Origin":"Deterministic","SourceThreadId":null},"VerifierName":"none"}""";
        var completed = DateTimeOffset.UtcNow;
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "h", ReviewKind.Full,
                completed.AddMinutes(-5), completed, Success: true,
                [new StoredFinding("k1", "rule", "high", "title", "f.cs", 1, 42, fixJson)]),
            CancellationToken.None);

        var last = await _Store.GetLastCompletedRunAsync(Key, CancellationToken.None);
        var finding = Assert.Single(last!.Findings!);
        Assert.Equal(fixJson, finding.AppliedFixJson);
    }

    [Fact]
    public async Task PruneAsync_returns_zero_when_nothing_is_prunable()
    {
        var pruned = await _Store.PruneAsync(DateTimeOffset.UtcNow, minRunsPerPr: 1, CancellationToken.None);

        Assert.Equal(0, pruned);
        Assert.Empty(await _Store.GetRecentRunsAsync(Key, 10, CancellationToken.None));
    }

    [Fact]
    public async Task Retention_preserves_unresolved_resolve_push_intents_and_their_runs()
    {
        var now = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        var unresolvedRunId = Guid.NewGuid();
        var recentRunId = Guid.NewGuid();
        await _Store.SaveRunAsync(new ReviewRun(unresolvedRunId, Key, "head-old", ReviewKind.Full,
            now.AddDays(-20), now.AddDays(-19), false, [], Pipeline: "Resolve"), CancellationToken.None);
        await _Store.SaveRunAsync(new ReviewRun(recentRunId, Key, "head-new", ReviewKind.Full,
            now.AddDays(-2), now.AddDays(-1), true, [], Pipeline: "Resolve"), CancellationToken.None);
        var action = new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "commit", "fix(resolve): update value", "Fixed in commit.");
        await _Store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(unresolvedRunId, "head-old", "feature",
            ["commit"], [action], "Resolve summary", true, now.AddDays(-20), null, new HashSet<int>(), false),
            CancellationToken.None);

        Assert.Equal(0, await _Store.PruneAsync(now, minRunsPerPr: 1, CancellationToken.None));
        Assert.NotNull(await _Store.GetRunAsync(unresolvedRunId, CancellationToken.None));
        Assert.NotNull(await _Store.GetResolvePushIntentAsync(Key, unresolvedRunId, CancellationToken.None));

        await _Store.ConfirmResolvePushIntentAsync(Key, unresolvedRunId, now, CancellationToken.None);
        await _Store.MarkResolvePushIntentReplyPostedAsync(Key, unresolvedRunId, 42, CancellationToken.None);
        await _Store.MarkResolvePushIntentSummaryPostedAsync(Key, unresolvedRunId, CancellationToken.None);
        Assert.Equal(1, await _Store.PruneAsync(now, minRunsPerPr: 1, CancellationToken.None));
        Assert.Null(await _Store.GetResolvePushIntentAsync(Key, unresolvedRunId, CancellationToken.None));
    }

    [Fact]
    public async Task Pending_resolve_intent_prs_are_bounded_and_resume_after_keyset_cursor()
    {
        var laterPr = Key with { PrId = Key.PrId + 1 };
        var action = new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "abc123", "fix(resolve): update value", "Fixed in abc123.");
        foreach (var pr in new[] { Key, laterPr })
        {
            var run = Guid.NewGuid();
            await _Store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(run, "head-pin", "feature/one",
                ["abc123"], [action], "Resolve summary", true, DateTimeOffset.UtcNow, null,
                new HashSet<int>(), false), CancellationToken.None);
        }

        var firstPage = await _Store.GetPendingResolvePushIntentPrsAsync(null, 1, CancellationToken.None);
        Assert.Equal([Key], firstPage);
        Assert.Equal([laterPr], await _Store.GetPendingResolvePushIntentPrsAsync(firstPage[^1], 1, CancellationToken.None));
        Assert.Empty(await _Store.GetPendingResolvePushIntentPrsAsync(laterPr, 1, CancellationToken.None));
    }

    [Fact]
    public async Task Resolve_actions_round_trip_and_reply_state_persist()
    {
        var runId = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        var action = new ResolveAction(0, runId, 42, TriageVerdict.Actionable,
            ResolutionOutcome.Fixed, "abc123", false, created, "Fixed in abc123.");

        await _Store.SaveResolveActionsAsync(Key, runId, [action], CancellationToken.None);

        var loaded = Assert.Single(await _Store.GetResolveActionsAsync(Key, [42], CancellationToken.None));
        Assert.Equal(runId, loaded.RunId);
        Assert.Equal(42, loaded.ThreadId);
        Assert.Equal(TriageVerdict.Actionable, loaded.Verdict);
        Assert.Equal("Fixed in abc123.", loaded.ReplyText);
        Assert.Equal(ResolutionOutcome.Fixed, loaded.Outcome);
        Assert.Equal("abc123", loaded.CommitSha);
        Assert.False(loaded.ReplyPosted);
        Assert.Equal(created, loaded.CreatedAt);

        await _Store.MarkResolveActionRepliedAsync(loaded.Id, CancellationToken.None);
        var replied = Assert.Single(await _Store.GetResolveActionsAsync(Key, [42], CancellationToken.None));
        Assert.True(replied.ReplyPosted);
    }

    [Fact]
    public async Task Resolve_push_intents_are_run_scoped_immutable_and_recoverable()
    {
        var firstRun = Guid.NewGuid();
        var created = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        var action = new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "abc123", "fix(resolve): update value", "Fixed in abc123.");
        var intent = new ResolvePushIntent(firstRun, "head-pin", "feature/one", ["abc123"], [action],
            "Resolve summary", true, created, null, new HashSet<int>(), false);
        await _Store.SaveResolvePushIntentAsync(Key, intent, CancellationToken.None);

        var secondRun = Guid.NewGuid();
        var secondIntent = intent with
        {
            RunId = secondRun, BranchName = "feature/two", Actions = [action with { ReplyText = "New command." }],
        };
        await _Store.SaveResolvePushIntentAsync(Key, secondIntent, CancellationToken.None);

        var reopened = new SqliteFindingStore(_ConnectionString);
        var original = Assert.IsType<ResolvePushIntent>(
            await reopened.GetResolvePushIntentAsync(Key, firstRun, CancellationToken.None));
        Assert.Equal("head-pin", original.PinnedHeadSha);
        Assert.Equal("feature/one", original.BranchName);
        Assert.Equal(["abc123"], original.CommitShas);
        Assert.Equal(action, Assert.Single(original.Actions));
        Assert.Equal("Resolve summary", original.SummaryText);
        Assert.False(original.SummaryPosted);
        Assert.Empty(original.RepliedThreadIds);

        await reopened.ConfirmResolvePushIntentAsync(Key, firstRun, created.AddMinutes(1), CancellationToken.None);
        await reopened.MarkResolvePushIntentReplyPostedAsync(Key, firstRun, 42, CancellationToken.None);
        await reopened.MarkResolvePushIntentSummaryPostedAsync(Key, firstRun, CancellationToken.None);
        var confirmed = Assert.IsType<ResolvePushIntent>(
            await reopened.GetResolvePushIntentAsync(Key, firstRun, CancellationToken.None));
        Assert.Equal(created.AddMinutes(1), confirmed.ConfirmedAt);
        Assert.Contains(42, confirmed.RepliedThreadIds);
        Assert.True(confirmed.SummaryPosted);

        var pending = await reopened.GetUnconfirmedResolvePushIntentsAsync(Key, CancellationToken.None);
        Assert.Equal(secondRun, Assert.Single(pending).RunId);
        Assert.Equal([Key], await reopened.GetPendingResolvePushIntentPrsAsync(null, 10, CancellationToken.None));
        await reopened.ConfirmResolvePushIntentAsync(Key, secondRun, created.AddMinutes(2), CancellationToken.None);
        var pendingReplies = await reopened.GetUnrepliedResolvePushIntentsAsync(Key, CancellationToken.None);
        Assert.Equal(secondRun, Assert.Single(pendingReplies).RunId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SaveResolvePushIntentAsync(
            Key, secondIntent with { PinnedHeadSha = "changed" }, CancellationToken.None));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmed_push_supersedes_deferred_actions_without_using_the_mutable_reply_path(bool sqlite)
    {
        IFindingStore store = sqlite ? _Store : new FakeFindingStore();
        var ct = TestContext.Current.CancellationToken;
        var created = DateTimeOffset.UtcNow;
        var previousRun = Guid.NewGuid();
        await store.SaveResolveActionsAsync(Key, previousRun,
            [new ResolveAction(0, previousRun, 42, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, false, created.AddMinutes(-1), "Stale deferred reply")], ct);
        var otherPr = Key with { PrId = Key.PrId + 1 };
        await store.SaveResolveActionsAsync(otherPr, previousRun,
            [new ResolveAction(0, previousRun, 42, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, false, created.AddMinutes(-1))], ct);
        var run = Guid.NewGuid();
        var action = new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "commit", "fix(resolve): update", "Captured fixed reply");
        await store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(run, "head", "feature",
            ["commit"], [action, action with { ThreadId = 43 }], "Captured summary", true,
            created, null, new HashSet<int>(), false), ct);
        Assert.Equal(ResolutionOutcome.Deferred, Assert.Single(await store.GetResolveActionsAsync(Key, [], ct)).Outcome);

        await store.ConfirmResolvePushIntentAsync(Key, run, created.AddMinutes(1), ct);
        await store.ConfirmResolvePushIntentAsync(Key, run, created.AddMinutes(2), ct);
        if (sqlite) store = new SqliteFindingStore(_ConnectionString);

        var projected = await store.GetResolveActionsAsync(Key, [], ct);
        Assert.Equal(2, projected.Count);
        Assert.All(projected, item =>
        {
            Assert.Equal(run, item.RunId);
            Assert.Equal(ResolutionOutcome.Fixed, item.Outcome);
            Assert.Equal("commit", item.CommitSha);
            Assert.Equal(created, item.CreatedAt);
            Assert.Equal(action.ReplyText, item.ReplyText);
            Assert.True(item.ReplyPosted);
        });
        Assert.Equal(ResolutionOutcome.Deferred, Assert.Single(await store.GetResolveActionsAsync(otherPr, [], ct)).Outcome);
        var intent = Assert.IsType<ResolvePushIntent>(await store.GetResolvePushIntentAsync(Key, run, ct));
        Assert.Equal(created.AddMinutes(1), intent.ConfirmedAt);
        Assert.Empty(intent.RepliedThreadIds);
        Assert.False(intent.SummaryPosted);
        Assert.Equal(action, intent.Actions[0]);
    }

    [Fact]
    public async Task Confirmation_and_action_projection_roll_back_together_on_write_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        var run = Guid.NewGuid();
        await _Store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(run, "head", "feature", ["commit"],
            [new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                "commit", "fix(resolve): update", "Captured reply")], "Captured summary", true,
            DateTimeOffset.UtcNow, null, new HashSet<int>(), false), ct);
        await using (var connection = new SqliteConnection(_ConnectionString))
        {
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailResolveProjection BEFORE INSERT ON ResolveActions BEGIN SELECT RAISE(ABORT,'projection unavailable'); END;";
            await command.ExecuteNonQueryAsync(ct);
        }

        await Assert.ThrowsAsync<DbUpdateException>(() => _Store.ConfirmResolvePushIntentAsync(Key, run, DateTimeOffset.UtcNow, ct));

        var reopened = new SqliteFindingStore(_ConnectionString);
        Assert.Null((await reopened.GetResolvePushIntentAsync(Key, run, ct))!.ConfirmedAt);
        Assert.Empty(await reopened.GetResolveActionsAsync(Key, [], ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_confirmation_does_not_replace_a_newer_request_or_extend_its_watermark(bool sqlite)
    {
        IFindingStore store = sqlite ? _Store : new FakeFindingStore();
        var ct = TestContext.Current.CancellationToken;
        var created = DateTimeOffset.UtcNow;
        var run = Guid.NewGuid();
        await store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(run, "head", "feature", ["commit"],
            [new ResolvePushIntentAction(42, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                "commit", "fix(resolve): update", "Captured reply")], "Captured summary", true,
            created, null, new HashSet<int>(), false), ct);
        await store.ConfirmResolvePushIntentAsync(Key, run, created.AddMinutes(1), ct);
        var newerRun = Guid.NewGuid();
        await store.SaveResolveActionsAsync(Key, newerRun,
            [new ResolveAction(0, newerRun, 42, TriageVerdict.Question, ResolutionOutcome.Question,
                null, false, created.AddMinutes(2), "Newer reply")], ct);

        await store.ConfirmResolvePushIntentAsync(Key, run, created.AddDays(1), ct);
        if (sqlite) store = new SqliteFindingStore(_ConnectionString);

        var newer = Assert.Single(await store.GetResolveActionsAsync(Key, [], ct));
        Assert.Equal(newerRun, newer.RunId);
        Assert.Equal(ResolutionOutcome.Question, newer.Outcome);
        Assert.Equal(created.AddMinutes(2), newer.CreatedAt);
        Assert.Equal("Newer reply", newer.ReplyText);
        Assert.False(newer.ReplyPosted);
    }

    [Fact]
    public async Task Saving_a_new_comment_action_resets_previous_reply_state_and_watermark()
    {
        var firstRun = Guid.NewGuid();
        var first = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        await _Store.SaveResolveActionsAsync(Key, firstRun,
            [new ResolveAction(0, firstRun, 42, TriageVerdict.Question, ResolutionOutcome.Question, null, false, first)],
            CancellationToken.None);
        var original = Assert.Single(await _Store.GetResolveActionsAsync(Key, [42], CancellationToken.None));
        await _Store.MarkResolveActionRepliedAsync(original.Id, CancellationToken.None);

        var secondRun = Guid.NewGuid();
        var second = first.AddHours(1);
        await _Store.SaveResolveActionsAsync(Key, secondRun,
            [new ResolveAction(0, secondRun, 42, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "def456", false, second)],
            CancellationToken.None);

        var updated = Assert.Single(await _Store.GetResolveActionsAsync(Key, [42], CancellationToken.None));
        Assert.Equal(secondRun, updated.RunId);
        Assert.Equal(second, updated.CreatedAt);
        Assert.False(updated.ReplyPosted);
        Assert.Equal("def456", updated.CommitSha);
    }

    [Fact]
    public async Task Last_completed_resolve_run_returns_latest_successful_watermark_only()
    {
        var first = new DateTimeOffset(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        var second = first.AddHours(1);
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "resolve-1", ReviewKind.Full,
            first.AddMinutes(-5), first, true, [], first.AddMinutes(-1), "Resolve"), CancellationToken.None);
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "failed", ReviewKind.Full,
            second.AddMinutes(-5), second, false, [], second, "Resolve"), CancellationToken.None);
        await _Store.SaveRunAsync(new ReviewRun(Guid.NewGuid(), Key, "review", ReviewKind.Full,
            second.AddMinutes(1), second.AddMinutes(2), true, [], second.AddMinutes(2)), CancellationToken.None);

        var loaded = await _Store.GetLastCompletedResolveRunAsync(Key, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("resolve-1", loaded.HeadSha);
        Assert.Equal("Resolve", loaded.Pipeline);
        Assert.Equal(first.AddMinutes(-1), loaded.LastObservedCommentAt);
    }
}
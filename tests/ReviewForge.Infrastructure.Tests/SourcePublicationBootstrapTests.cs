using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourcePublicationBootstrapTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static SourcePublicationEnvelope Bootstrap(ReviewRun run, FakePullRequestSource source) =>
        SourcePublicationEnvelope.Bootstrap(new(run, source.Pr, source.User,
            new() { GoodPractices = ["original"] }, [], [1], [], [],
            new(RunKind.Review, "FixCommand", true, 42, run.StartedAt, run.HeadSha,
                [new(new(42, new("a.cs", 1, 1), "original instruction", "original quote"), source.Pr.CreatorId, run.StartedAt)], ["a.cs"])));

    private static SourcePublicationProgress Freeze(SourcePublicationProgress progress, params SourceFindingBinding[] bindings)
        => progress with { Allocations = bindings };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_inputs_survive_policy_append_crash_then_atomic_one_time_allocation(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var payloads = Enumerable.Range(1, 3).Select(i => new RichFinding { DedupeKey = $"key{i}", RuleId = "bug", Title = "Issue",
                Severity = "high", Category = "bug", Description = "claim", Anchor = new("a.cs", i, i) }).ToArray();
            var observations = payloads.Select(p => FindingEvidence.Model(p)).ToArray();
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now.AddDays(-10), null, false,
                payloads.Select(p => new StoredFinding(p.DedupeKey!, p.RuleId, p.Severity, p.Title, "a.cs", p.Anchor!.StartLine, null,
                    FindingJson: JsonSerializer.Serialize(p, Json))).ToArray(), FindingObservations: observations);
            await store.SaveRunAsync(run, ct);
            var initial = Bootstrap(run, source);
            var saved = await store.CreateSourcePublicationAsync(initial, ct); // No decision exists yet.
            Assert.Empty(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
            Assert.False(saved.IsComplete);
            var bindings = observations.Take(2).Select((o, i) => new SourceFindingBinding(new(1, run.HeadSha, source.User.Id, o.Id.ToString("N"), o.DedupeKey!,
                new(new("a.cs", i + 1, i + 1), $"literal {i}", null, null, null, $"update {i}"), null, null, false), 1, DecisionOrigin.Policy, "policy:auto")).ToArray();
            foreach (var b in bindings)
                Assert.True(await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(
                    FindingDecision.PolicyApproval(run.Id, b.Intent.FindingId, run.HeadSha, now), 0, ct));
            // Lost append response/restart: reread actual events, never synthesize or duplicate approval.
            if (sqlite) store = new SqliteFindingStore(connection);
            Assert.Equal(2, (await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct)).Count);
            saved = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            Assert.Equal(JsonSerializer.Serialize(initial.Snapshot, Json), JsonSerializer.Serialize(saved.Snapshot, Json));
            var crossKey = bindings[1] with { Intent = bindings[1].Intent with { FindingId = bindings[0].Intent.FindingId } };
            await Assert.ThrowsAsync<ArgumentException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(saved.Progress, crossKey), ct));
            Assert.False((await store.GetSourcePublicationAsync(run.Id, ct))!.PlanFrozen);
            var lateBad = bindings[1] with { DecisionOrigin = DecisionOrigin.Human, DecisionActor = "header-key" };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(saved.Progress, bindings[0], lateBad), ct));
            Assert.Equal(0, (await store.GetSourcePublicationAsync(run.Id, ct))!.Revision);
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(saved.Progress, bindings), ct);
            Assert.False((await store.GetRunAsync(run.Id, ct))!.Success);
            Assert.Null((await store.GetRunAsync(run.Id, ct))!.CompletedAt);
            Assert.Equal(1, saved.Revision);
            var rebind = bindings[0].Intent with { Target = bindings[0].Intent.Target with { NewBody = "not the frozen root" } };
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateFindingPublicationIntentAsync(run.Id, rebind, ct));
            Assert.Null((await store.GetRunAsync(run.Id, ct))!.Findings[0].PublicationIntent);
            Assert.Equal(JsonSerializer.Serialize(initial.Snapshot, Json), JsonSerializer.Serialize(saved.Snapshot, Json));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, saved.Progress, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 1, Freeze(saved.Progress, bindings.Reverse().ToArray()), ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 1, Freeze(saved.Progress), ct));
            Assert.Equal(1, (await store.CreateSourcePublicationAsync(initial, ct)).Revision);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveRunAsync(run with { Findings = [] }, ct));
            // Source-complete is about the original allocated set, not any future manual publication.
            await store.SaveRunAsync(run with { Success = true, CompletedAt = now.AddDays(-9) }, ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceSourcePublicationAsync(run.Id, 1,
                saved.Progress with { SourceReviewPersisted = true, SourceCompleted = true, SummaryBody = "summary", SummaryAttempted = true, SummaryThreadId = 9 }, ct));
            await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "new", StartedAt = now, CompletedAt = now, Success = true }, ct);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Equal(2, (await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct)).Count);
            foreach (var b in bindings)
            {
                await store.CreateFindingPublicationIntentAsync(run.Id, b.Intent, ct);
                await store.AttemptFindingPublicationAsync(run.Id, b.Intent, ct);
                await store.RecordFindingPublicationAsync(run.Id, b.Intent.DedupeKey, b.Intent.DedupeKey == "key1" ? 41 : 42, true, ct);
            }
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 1, saved.Progress with { SourceReviewPersisted = true, SourceCompleted = true,
                SummaryBody = "summary", SummaryAttempted = true, SummaryThreadId = 9 }, ct);
            Assert.True(saved.IsComplete);
            var manual = new FindingPublicationIntent(1, run.HeadSha, source.User.Id, observations[2].Id.ToString("N"), "key3",
                new(new("a.cs", 3, 3), "later manual root", null, null, null, "later manual update"), null, null, false);
            await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, manual.FindingId, run.HeadSha,
                FindingDecisionState.Approved, null, "header-key", now, 1), 0, ct);
            await store.CreateFindingPublicationIntentAsync(run.Id, manual, ct);
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 2, saved.Progress, ct);
            Assert.True(saved.IsComplete); // Later manual output never reopens original pipeline obligations.
            await store.SaveRunAsync(run, ct);
            var currentRun = (await store.GetRunAsync(run.Id, ct))!;
            Assert.True(currentRun.Success); Assert.Equal(41, currentRun.Findings[0].ThreadId);
            Assert.True(currentRun.FindingObservations![0].NewlyPosted);
            Assert.Equal(manual, currentRun.Findings[2].PublicationIntent);
            var latest = FindingDecision.Record(run.Id, bindings[0].Intent.FindingId, run.HeadSha, FindingDecisionState.Rejected,
                "later judgment", "header-key", now, 2);
            await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(latest, 1, ct);
            Assert.False(FindingEligibility.CanPublish(currentRun, latest.FindingId, latest));
            Assert.Equal(1, (await store.GetSourcePublicationAsync(run.Id, ct))!.FindingBindings[0].DecisionVersion);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Freeze_rejects_noncurrent_or_ineligible_allocations_without_partial_state(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-matrix-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            foreach (var problem in new[] { "missing", "rejected", "deferred", "pending", "stale-version", "policy-unverified", "unknown",
                "failed", "verifier-rejected", "location", "applied-fix", "head", "id", "writer", "origin", "actor", "anchor",
                "attempted", "published", "retired", "original-intent", "observation-attempted", "observation-posted", "human-unverified" })
            {
                var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
                var payload = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug",
                    Description = "claim", Anchor = new("a.cs", 1, 1) };
                var observation = FindingEvidence.Model(payload, problem is "policy-unverified" or "human-unverified"
                    ? FindingVerificationStatus.Unverified : FindingVerificationStatus.Confirmed);
                observation = problem switch
                {
                    "unknown" => observation with { Origin = CandidateOrigin.Unknown },
                    "failed" => observation with { Verification = FindingVerificationStatus.Failed },
                    "verifier-rejected" => observation with { Verification = FindingVerificationStatus.Rejected },
                    "location" => observation with { ValidatedLocation = null },
                    "observation-attempted" => observation with { PublicationAttempted = true },
                    "observation-posted" => observation with { NewlyPosted = true },
                    _ => observation,
                };
                if (problem == "applied-fix") payload = payload with { AppliedFix = new("key", new("a.cs", 1, 1, "replacement", "why")) };
                var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false,
                    [new("key", "bug", "high", "Issue", "a.cs", 1, null, FindingJson: JsonSerializer.Serialize(payload, Json))], FindingObservations: [observation]);
                await store.SaveRunAsync(run, ct);
                var initial = await store.CreateSourcePublicationAsync(Bootstrap(run, source), ct);
                var id = observation.Id.ToString("N");
                var state = problem switch { "rejected" => FindingDecisionState.Rejected, "deferred" => FindingDecisionState.Deferred,
                    "pending" => FindingDecisionState.Pending, _ => FindingDecisionState.Approved };
                if (problem != "missing")
                    await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, state,
                        state == FindingDecisionState.Rejected ? "not actionable" : null, "header-key", now, 1), 0, ct);
                if (problem == "stale-version")
                    await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha,
                        FindingDecisionState.Approved, null, "header-key", now, 2), 1, ct);
                var intent = new FindingPublicationIntent(1, run.HeadSha, source.User.Id, id, "key",
                    new(new("a.cs", 1, 1), "literal", null, null, null, "update"), null, null, false);
                if (problem is "attempted" or "published" or "retired" or "original-intent")
                {
                    await store.CreateFindingPublicationIntentAsync(run.Id, intent, ct);
                    if (problem is "attempted" or "published") await store.AttemptFindingPublicationAsync(run.Id, intent, ct);
                    if (problem == "published") await store.RecordFindingPublicationAsync(run.Id, "key", 9, true, ct);
                    if (problem == "retired") await store.RetireFindingPublicationAsync(run.Id, intent, "head-changed", ct);
                    if (problem == "original-intent") intent = intent with { Target = intent.Target with { NewBody = "replacement" } };
                }
                intent = problem switch
                {
                    "head" => intent with { HeadSha = "new" }, "id" => intent with { FindingId = Guid.NewGuid().ToString("N") },
                    "writer" => intent with { WriterId = "other" }, "anchor" => intent with { Target = intent.Target with { NewAnchor = new("wrong.cs", 1, 1) } },
                    _ => intent,
                };
                var binding = new SourceFindingBinding(intent, 1, DecisionOrigin.Human, "header-key");
                binding = problem switch
                {
                    "policy-unverified" => binding with { DecisionOrigin = DecisionOrigin.Policy, DecisionActor = "policy:auto" },
                    "origin" => binding with { DecisionOrigin = DecisionOrigin.Unknown },
                    "actor" => binding with { DecisionActor = "policy:auto" }, _ => binding,
                };
                if (problem == "human-unverified")
                {
                    var frozen = await store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(initial.Progress, binding), ct);
                    Assert.True(frozen.PlanFrozen);
                    continue;
                }
                var failure = await Record.ExceptionAsync(() => store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(initial.Progress, binding), ct));
                Assert.True(failure is ArgumentException or InvalidOperationException, $"{problem}: {failure}");
                var current = (await store.GetSourcePublicationAsync(run.Id, ct))!;
                Assert.Equal(0, current.Revision); Assert.False(current.PlanFrozen); Assert.Null(current.Progress.Allocations);
            }
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Raw_ineligible_audit_and_zero_allocations_survive_reopen_retention_and_stale_saves(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-raw-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var payload = new RichFinding { DedupeKey = "raw", RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug", Description = "claim", Anchor = new("a.cs", 1, 1) };
            var observations = new[] { FindingVerificationStatus.Unverified, FindingVerificationStatus.Rejected, FindingVerificationStatus.Failed }
                .Select(s => FindingEvidence.Model(payload, s) with { Origin = CandidateOrigin.Unknown, ValidatedLocation = null }).ToArray();
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now.AddDays(-10), null, false,
                [new("raw", "bug", "high", "Issue", "a.cs", 1, null, FindingJson: JsonSerializer.Serialize(payload, Json))],
                LastObservedCommentAt: now.AddDays(-11), FindingObservations: observations);
            await store.SaveRunAsync(run, ct);
            var initial = Bootstrap(run, source);
            var saved = await store.CreateSourcePublicationAsync(initial, ct);
            await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, observations[0].Id.ToString("N"), run.HeadSha,
                FindingDecisionState.Deferred, null, "header-key", now, 1), 0, ct);
            await ((IRunExecutionStore)store).FinalizeExecutionAsync(run.Id, now, ct);
            if (sqlite) store = new SqliteFindingStore(connection);
            saved = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            Assert.Equal(run.LastObservedCommentAt, saved.Snapshot.Run.LastObservedCommentAt);
            Assert.Equal(observations.Select(o => o.Id), saved.Snapshot.Run.FindingObservations!.Select(o => o.Id));
            Assert.Equal(42, saved.Snapshot.Request!.FixThreadId);
            Assert.Equal("FixCommand", saved.Snapshot.Request.Trigger);
            Assert.True(saved.Snapshot.Request.ForceReview);
            Assert.Equal("original instruction", saved.Snapshot.Request.Commands[0].Command.Instruction);
            saved.Snapshot.Request.Commands[0] = saved.Snapshot.Request.Commands[0] with { Command = saved.Snapshot.Request.Commands[0].Command with { Instruction = "changed" } };
            saved.Snapshot.Request.ChangedFiles[0] = "changed.cs";
            saved.Snapshot.Narrative.GoodPractices![0] = "caller mutation";
            saved.Snapshot.RequiredCriteriaIds[0] = 999;
            ((IList<FindingObservation>)saved.Snapshot.Run.FindingObservations!)[0] = observations[0] with { Origin = CandidateOrigin.Analyzer };
            var detached = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            Assert.Equal("original", detached.Snapshot.Narrative.GoodPractices![0]);
            Assert.Equal("original instruction", detached.Snapshot.Request!.Commands[0].Command.Instruction);
            Assert.Equal("a.cs", detached.Snapshot.Request.ChangedFiles[0]);
            Assert.Equal(CandidateOrigin.Unknown, detached.Snapshot.Run.FindingObservations![0].Origin);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateSourcePublicationAsync(initial with
                { Snapshot = initial.Snapshot with { Request = initial.Snapshot.Request! with { FixThreadId = 99 } } }, ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveRunAsync(run with { FindingObservations = [] }, ct));
            await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "new", StartedAt = now, CompletedAt = now, Success = true }, ct);
            Assert.Equal(0, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.Single(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
            Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(run.Id, ct));
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(initial.Progress), ct);
            await store.CompleteRunAsync(run.Id, run.Pr, run.HeadSha, run.StartedAt, now.AddDays(-9), ct);
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 1, saved.Progress with { SourceReviewPersisted = true,
                SourceCompleted = true, SummaryBody = "audit only", SummaryAttempted = true, SummaryThreadId = 7 }, ct);
            Assert.True(saved.IsComplete);
            Assert.Equal(1, await store.PruneAsync(now.AddDays(-1), 1, ct));
            Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(run.Id, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Fact]
    public async Task SQLite_failed_freeze_rolls_back_and_unknown_format_cannot_downgrade()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-rollback-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var store = new SqliteFindingStore(connection); var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false, [], FindingObservations: []);
            await store.SaveRunAsync(run, ct);
            var initial = await store.CreateSourcePublicationAsync(Bootstrap(run, source), ct);
            await using var db = new Microsoft.Data.Sqlite.SqliteConnection(connection); await db.OpenAsync(ct);
            await using var sql = db.CreateCommand();
            sql.CommandText = "CREATE TRIGGER FailFreeze BEFORE UPDATE ON SourcePublications BEGIN SELECT RAISE(ABORT,'unavailable'); END;";
            await sql.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(initial.Progress), ct));
            var reopened = (await new SqliteFindingStore(connection).GetSourcePublicationAsync(run.Id, ct))!;
            Assert.False(reopened.PlanFrozen); Assert.Equal(0, reopened.Revision);
            Assert.True(initial.SameSnapshot(reopened));
            sql.CommandText = "DROP TRIGGER FailFreeze; UPDATE SourcePublications SET EnvelopeJson=json_set(EnvelopeJson,'$.format',3);";
            await sql.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<ArgumentException>(() => store.GetSourcePublicationAsync(run.Id, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateSourcePublicationAsync(initial, ct));
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_source_authority_cannot_be_created_before_or_after_bootstrap(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-authority-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            foreach (var legacyFirst in new[] { false, true })
            {
                var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false, [], FindingObservations: []);
                await store.SaveRunAsync(run, ct);
                var selection = new FixContinuationSelection(run.Id, run.HeadSha, new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.Single, null, null, 2),
                    [new("key", FixOrigin.Deterministic, new("a.cs", 1, 1, "replacement", "why"), null, null)])
                    { Pr = run.Pr, SourceReview = new(run, source.Pr, source.User, new(), [], [], "legacy summary") };
                var fixes = (IFixContinuationStore)store;
                if (legacyFirst)
                {
                    await fixes.CreateFixContinuationAsync(selection, ct);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateSourcePublicationAsync(Bootstrap(run, source), ct));
                    Assert.Null(await store.GetSourcePublicationAsync(run.Id, ct));
                }
                else
                {
                    await store.CreateSourcePublicationAsync(Bootstrap(run, source), ct);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => fixes.CreateFixContinuationAsync(selection, ct));
                    Assert.Null(await fixes.GetFixContinuationAsync(run.Id, ct));
                }
            }
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unfrozen_zero_scope_cannot_complete_but_explicit_frozen_empty_can(bool sqlite)
    {
        var path = Path.Combine(Path.GetTempPath(), $"bootstrap-empty-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False"; var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
            var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now.AddDays(-10), null, false, [], FindingObservations: []);
            await store.SaveRunAsync(run, ct);
            var initial = Bootstrap(run, source);
            var saved = await store.CreateSourcePublicationAsync(initial, ct);
            await store.SaveRunAsync(run with { Success = true, CompletedAt = now }, ct);
            var done = saved.Progress with { SourceReviewPersisted = true, SourceCompleted = true, SummaryBody = "empty", SummaryAttempted = true, SummaryThreadId = 3 };
            await Assert.ThrowsAsync<ArgumentException>(() => store.AdvanceSourcePublicationAsync(run.Id, 0, done, ct));
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 0, Freeze(saved.Progress), ct);
            Assert.False(saved.IsComplete);
            if (sqlite) store = new SqliteFindingStore(connection);
            saved = (await store.GetSourcePublicationAsync(run.Id, ct))!;
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 1, saved.Progress with { SourceReviewPersisted = true }, ct);
            Assert.False(saved.IsComplete); // persisted bit does not settle summary.
            saved = await store.AdvanceSourcePublicationAsync(run.Id, 2, saved.Progress with
                { SourceCompleted = true, SummaryBody = "empty", SummaryAttempted = true, SummaryThreadId = 3 }, ct);
            Assert.True(saved.IsComplete);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }
}

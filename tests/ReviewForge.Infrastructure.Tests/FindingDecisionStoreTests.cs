using Microsoft.Data.Sqlite;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FindingDecisionStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"decisions-{Guid.NewGuid():N}.db");
    private string Connection => $"Data Source={_Path};Pooling=False";

    public FindingDecisionStoreTests()
        => new SqliteDatabaseInitializer(Connection).InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
    private static ReviewRun Run() => new(Guid.NewGuid(), new("o", "p", "r", 1), "head", ReviewKind.Full,
        DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(-1), true,
        [new("finding", "rule", "high", "Issue", null, null, null, FindingJson: "{}")]);
    private static FindingDecision Decision(ReviewRun run, long version, FindingDecisionState state = FindingDecisionState.Approved)
        => FindingDecision.Record(run.Id, "finding", run.HeadSha, state,
            state == FindingDecisionState.Rejected ? "Not actionable" : null, "dashboard-session", DateTimeOffset.UtcNow, version);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Immutable_history_latest_and_concurrency_have_adapter_parity(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(Connection) : new FakeFindingStore();
        var decisions = (IFindingDecisionStore)store;
        var run = Run();
        await store.SaveRunAsync(run, ct);
        Assert.Empty(await decisions.GetFindingDecisionsAsync(run.Id, ct));
        var first = Decision(run, 1);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            var writer = sqlite ? new SqliteFindingStore(Connection) : decisions;
            return await writer.TryAppendFindingDecisionAsync(first, 0, ct);
        }, ct)));
        Assert.Single(results, x => x);
        Assert.True(await decisions.TryAppendFindingDecisionAsync(Decision(run, 2, FindingDecisionState.Rejected), 1, ct));
        Assert.False(await decisions.TryAppendFindingDecisionAsync(first, 0, ct));
        var updates = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            IFindingDecisionStore writer = sqlite ? new SqliteFindingStore(Connection) : decisions;
            return await writer.TryAppendFindingDecisionAsync(Decision(run, 3, FindingDecisionState.Deferred), 2, ct);
        }, ct)));
        Assert.Single(updates, x => x);
        if (sqlite) decisions = new SqliteFindingStore(Connection);
        var latest = Assert.Single(await decisions.GetFindingDecisionsAsync(run.Id, ct));
        Assert.Equal(3, latest.Version);
        var rejected = (await decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 2, ct))[1];
        Assert.Equal("Not actionable", rejected.Reason);
        Assert.Equal("dashboard-session", latest.Actor);
        Assert.Equal(new long[] { 3, 2, 1 }, (await decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 100, ct)).Select(d => d.Version));
        Assert.Single(await decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 1, ct));
        Assert.Empty(await decisions.GetFindingDecisionsAsync(Guid.NewGuid(), ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 0, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 101, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => decisions.TryAppendFindingDecisionAsync(first, 1, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => decisions.TryAppendFindingDecisionAsync(Decision(run with { HeadSha = "other" }, 3), 2, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => decisions.TryAppendFindingDecisionAsync(Decision(run with { Id = Guid.NewGuid() }, 1), 0, ct));
        await store.SaveRunAsync(run with { Id = Guid.NewGuid(), HeadSha = "next" }, ct);
        Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow, 0, ct));
        Assert.Empty(await decisions.GetFindingDecisionHistoryAsync(run.Id, "finding", 100, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Updating_an_older_run_does_not_change_prune_retention_order(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(Connection) : new FakeFindingStore();
        var decisions = (IFindingDecisionStore)store;
        var older = Run();
        var newer = Run();
        await store.SaveRunAsync(older, ct);
        await store.SaveRunAsync(newer, ct);
        await decisions.TryAppendFindingDecisionAsync(Decision(older, 1), 0, ct);
        await store.SaveRunAsync(older with { CompletedAt = DateTimeOffset.UtcNow }, ct);

        Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow, 1, ct));

        Assert.Null(await store.GetRunAsync(older.Id, ct));
        Assert.NotNull(await store.GetRunAsync(newer.Id, ct));
        Assert.Empty(await decisions.GetFindingDecisionHistoryAsync(older.Id, "finding", 100, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Typed_policy_and_human_origins_reopen_and_never_override_a_prior_human_decision(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        IFindingStore store = sqlite ? new SqliteFindingStore(Connection) : new FakeFindingStore();
        var decisions = (IFindingDecisionStore)store;
        var finding = new RichFinding { DedupeKey = "key", RuleId = "homoglyph/test", Title = "Issue", Severity = "high", Category = "security", Description = "Evidence", Anchor = new("code.cs", 1, 1) };
        var observation = FindingEvidence.Model(finding);
        var id = observation.Id.ToString("N");
        var run = Run() with { FindingObservations = [observation], Findings =
            [new("key", finding.RuleId, finding.Severity, finding.Title, null, null, null, FindingJson: observation.FindingJson)] };
        await store.SaveRunAsync(run, ct);
        var policy = FindingDecision.PolicyApproval(run.Id, id, run.HeadSha, DateTimeOffset.UtcNow);
        Assert.True(await decisions.TryAppendFindingDecisionAsync(policy, 0, ct));
        if (sqlite) { store = new SqliteFindingStore(Connection); decisions = (IFindingDecisionStore)store; }
        var reopenedRun = (await store.GetRunAsync(run.Id, ct))!;
        Assert.Equal(observation.ValidatedLocation, Assert.Single(reopenedRun.FindingObservations!).ValidatedLocation);
        Assert.NotNull(reopenedRun.FindingObservations![0].ValidatedLocation);
        Assert.True(FindingEligibility.CanPublish(reopenedRun, id, policy));
        var legacyJson = System.Text.Json.Nodes.JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(observation))!;
        legacyJson.AsObject().Remove(nameof(FindingObservation.ValidatedLocation));
        var legacyObservation = System.Text.Json.JsonSerializer.Deserialize<FindingObservation>(legacyJson.ToJsonString())!;
        var legacy = reopenedRun with { Id = Guid.NewGuid(), FindingObservations = [legacyObservation] };
        await store.SaveRunAsync(legacy, ct);
        var legacyApproval = FindingDecision.Record(legacy.Id, id, "head", FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(await decisions.TryAppendFindingDecisionAsync(legacyApproval, 0, ct));
        if (sqlite) store = new SqliteFindingStore(Connection);
        var restoredLegacy = (await store.GetRunAsync(legacy.Id, ct))!;
        Assert.Null(Assert.Single(restoredLegacy.FindingObservations!).ValidatedLocation);
        Assert.False(FindingEligibility.CanPublish(restoredLegacy, id, legacyApproval));
        Assert.False(FindingEligibility.CanApprove(restoredLegacy, id, DecisionOrigin.Policy));
        Assert.Equal(CandidateOrigin.Model, Assert.Single(reopenedRun.FindingObservations!).Origin);
        Assert.Null(reopenedRun.FindingObservations![0].AnalyzerId);
        Assert.Equal(DecisionOrigin.Policy, (await decisions.GetFindingDecisionsAsync(run.Id, ct)).Single().Origin);
        Assert.False(await decisions.TryAppendFindingDecisionAsync(policy, 0, ct));
        var human = FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Rejected, "no", "header-key", DateTimeOffset.UtcNow, 2);
        Assert.True(await decisions.TryAppendFindingDecisionAsync(human, 1, ct));
        Assert.False(await decisions.TryAppendFindingDecisionAsync(policy, 0, ct));
        Assert.Equal(DecisionOrigin.Human, (await decisions.GetFindingDecisionsAsync(run.Id, ct)).Single().Origin);
        var unverified = run with { Id = Guid.NewGuid(), FindingObservations = [observation with { Verification = FindingVerificationStatus.Unverified }] };
        await store.SaveRunAsync(unverified, ct);
        await Assert.ThrowsAsync<ArgumentException>(() => decisions.TryAppendFindingDecisionAsync(
            FindingDecision.PolicyApproval(unverified.Id, id, run.HeadSha, DateTimeOffset.UtcNow), 0, ct));
        Assert.Empty(await decisions.GetFindingDecisionsAsync(unverified.Id, ct));
        var unknown = FindingDecision.Restore(unverified.Id, id, run.HeadSha, FindingDecisionState.Approved, null,
            "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(await decisions.TryAppendFindingDecisionAsync(unknown, 0, ct));
        Assert.Equal(DecisionOrigin.Unknown, (await decisions.GetFindingDecisionsAsync(unverified.Id, ct)).Single().Origin);
        Assert.False(FindingEligibility.CanPublish(unverified, id, unknown));
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

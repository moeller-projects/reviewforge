using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class SourceRuntimeDataStoreTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "source-runtime-store-" + Guid.NewGuid().ToString("N"));
    public SourceRuntimeDataStoreTests() => Directory.CreateDirectory(_Root);
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_data_and_bootstrap_commit_or_rollback_together_and_pending_lookup_is_pr_scoped(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "source.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
        var payload = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Claim", Severity = "high",
            Category = "bug", Description = "Original narrative evidence", Anchor = new("a.cs", 1, 1) };
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false,
            [new("key", "bug", "high", "Claim", "a.cs", 1, null, FindingJson: JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            FindingObservations: [FindingEvidence.Model(payload)]);
        await store.SaveRunAsync(run with { Findings = [], FindingObservations = null }, ct);
        var bootstrap = SourcePublicationEnvelope.Bootstrap(new(run, source.Pr, source.User, new() { ReviewSummary = "Original" }, [], [], [], [],
            new(RunKind.Review, "Manual", true, null, now, "head-sha", [], ["a.cs"], false)));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveSourcePublicationDataAsync(run, bootstrap with { Revision = 1 }, ct));
        if (sqlite) store = new SqliteFindingStore(connection);
        Assert.Null(await store.GetSourcePublicationAsync(run.Id, ct));
        var shell = (await store.GetRunAsync(run.Id, ct))!;
        Assert.Null(shell.FindingObservations); Assert.Empty(shell.Findings);
        var saved = await store.SaveSourcePublicationDataAsync(run, bootstrap, ct);
        Assert.Single(await store.GetPendingSourcePublicationsAsync(run.Pr, ct));
        Assert.Empty(await store.GetPendingSourcePublicationsAsync(run.Pr with { PrId = 9 }, ct));
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(await store.SaveSourcePublicationDataAsync(run, bootstrap, ct)));
        Assert.Empty(await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveSourcePublicationDataAsync(run with { HeadSha = "other" }, bootstrap, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fix_reference_requires_frozen_original_inputs_policy_and_exact_allocated_target(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "source-reference.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var host = new FakePullRequestSource(); var now = DateTimeOffset.UtcNow;
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Claim", Severity = "high",
            Category = "bug", Description = "Frozen claim", Anchor = new("a.cs", 1, 1) };
        var observation = FindingEvidence.Model(finding);
        var run = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, now, null, false,
            [new("key", "bug", "high", "Claim", "a.cs", 1, null,
                FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            FindingObservations: [observation]);
        var policy = new FixContinuationPolicy(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.PerFix, null, null, 8);
        var input = new SelectedFixWork("key", FixOrigin.Deterministic, new("a.cs", 1, 1, "new", "Frozen input"), null, null);
        var target = new FixSourceTargetIntent(new("a.cs", 1, 1), "frozen root", null, null, null, "frozen update");
        var selection = new FixContinuationSelection(run.Id, run.HeadSha, policy, [input with { SourceTarget = target }])
            { Pr = run.Pr, SourcePublicationRunId = run.Id };
        await store.SaveRunAsync(run, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(selection, ct));
        var bootstrap = SourcePublicationEnvelope.Bootstrap(new(run, host.Pr, host.User, new(), [], [], [], [],
            new(RunKind.Review, "Manual", false, null, now, run.HeadSha, [], ["a.cs"], true),
            FixInputs: new(policy, [input])));
        var envelope = await store.CreateSourcePublicationAsync(bootstrap, ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(selection, ct));
        var id = observation.Id.ToString("N");
        await ((IFindingDecisionStore)store).TryAppendFindingDecisionAsync(FindingDecision.PolicyApproval(run.Id, id, run.HeadSha, now), 0, ct);
        var intent = new FindingPublicationIntent(1, run.HeadSha, host.User.Id, id, "key", target, null, null, true);
        await store.AdvanceSourcePublicationAsync(run.Id, envelope.Revision,
            envelope.Progress with { Allocations = [new(intent, 1, DecisionOrigin.Policy, "policy:auto")] }, ct);
        await ((IFixContinuationStore)store).CreateFixContinuationAsync(selection, ct);
        if (sqlite) store = new SqliteFindingStore(connection);
        var checkpoint = (await ((IFixContinuationStore)store).GetFixContinuationAsync(run.Id, ct))!;
        Assert.Null(checkpoint.Selection.SourceReview);
        Assert.Equal(run.Id, checkpoint.Selection.SourcePublicationRunId);
        Assert.Empty(checkpoint.Progress[0].SourceDeliveries);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(
            selection with { HeadSha = "other" }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(
            selection with { Policy = policy with { MaxAppliedFixes = 2 } }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(
            selection with { Items = [input with { SourceTarget = target with { NewBody = "replacement" } }] }, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ((IFixContinuationStore)store).CreateFixContinuationAsync(
            selection with { Items = [input with { Proposal = input.Proposal! with { Replacement = "unselected edit" }, SourceTarget = target }] }, ct));
        Assert.Equal(0, (await ((IFixContinuationStore)store).GetFixContinuationAsync(run.Id, ct))!.Revision);
    }

    [Fact]
    public async Task Sqlite_insert_interruption_rolls_back_data_without_an_orphaned_data_ready_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "rollback.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        var store = new SqliteFindingStore(connection); var source = new FakePullRequestSource();
        var shell = new ReviewRun(Guid.NewGuid(), new("o", "p", "r", 1), "head-sha", ReviewKind.Full, DateTimeOffset.UtcNow, null, false, []);
        await store.SaveRunAsync(shell, ct);
        var data = shell with { FindingObservations = [] };
        var bootstrap = SourcePublicationEnvelope.Bootstrap(new(data, source.Pr, source.User, new(), [], [], [], [],
            new(RunKind.Review, "Manual", false, null, shell.StartedAt, null, [], [], false)));
        await using (var db = new SqliteConnection(connection))
        {
            await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailBootstrap BEFORE INSERT ON SourcePublications BEGIN SELECT RAISE(ABORT,'bootstrap unavailable'); END;";
            await command.ExecuteNonQueryAsync(ct);
        }
        await Assert.ThrowsAsync<SqliteException>(() => store.SaveSourcePublicationDataAsync(data, bootstrap, ct));
        store = new SqliteFindingStore(connection);
        Assert.Null((await store.GetRunAsync(shell.Id, ct))!.FindingObservations);
        Assert.Null(await store.GetSourcePublicationAsync(shell.Id, ct));
    }
}

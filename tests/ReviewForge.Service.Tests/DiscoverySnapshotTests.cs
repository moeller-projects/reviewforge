using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DiscoverySnapshotTests
{
    [Fact]
    public async Task Only_completed_sweeps_replace_snapshot_and_restart_has_no_snapshot()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var service = new DiscoveryService(source, store, new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(),
            new DiscoveryOptions(), new RetentionOptions(), clock: clock);
        Assert.Null(service.LatestCompletedSweep);

        var first = await service.RunSweepAsync(ct);
        var snapshot = Assert.IsType<CompletedDiscoverySweep>(service.LatestCompletedSweep);
        Assert.Same(first, snapshot.Report);
        Assert.Equal(clock.GetUtcNow(), snapshot.CompletedAt);
        source.ThrowOnGetOpenPullRequests = new IOException("private failure detail");
        await Assert.ThrowsAsync<IOException>(() => service.RunSweepAsync(ct));
        Assert.Same(snapshot, service.LatestCompletedSweep);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSweepAsync(cancelled.Token));
        Assert.Same(snapshot, service.LatestCompletedSweep);

        source.ThrowOnGetOpenPullRequests = null;
        clock.Advance(TimeSpan.FromMinutes(1));
        var second = await service.RunSweepAsync(ct);
        Assert.Same(second, service.LatestCompletedSweep!.Report);
        Assert.Equal(clock.GetUtcNow(), service.LatestCompletedSweep.CompletedAt);
        Assert.NotSame(snapshot, service.LatestCompletedSweep);
        var restarted = new DiscoveryService(source, store, new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(),
            new DiscoveryOptions(), new RetentionOptions());
        Assert.Null(restarted.LatestCompletedSweep);
    }

    [Fact]
    public async Task Worklist_preserves_partial_recovery_progress_without_exposing_failure_detail()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource();
        var pr = new PrKey("o", "p", "r", 1);
        source.OpenPullRequests = [new(pr, source.Pr with { IsDraft = true }, "main", "alice", "Alice")];
        var store = new FakeFindingStore();
        for (var id = 1; id <= 2; id++)
        {
            var runId = Guid.NewGuid();
            store.SeedPushedFixes(pr, runId,
                [new(0, runId, $"key{id}", "abcdef123456", "fix", id, false, false, false, default)]);
            await store.ConfirmPushedFixesAsync(pr, runId, ct);
            source.Threads.Add(new(id, $"key{id}", ReviewThreadStatus.Active, []));
        }
        source.AfterReply = (_, _) => source.Pr = source.Pr with { SourceCommitSha = "moved" };
        var git = new FakeGitOps();
        var claims = new InFlightClaims();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var recovery = new PushedFixRecoveryService(store, source, git,
            new RepoCheckoutPool(git, new FakeWorkspaceFs(), "partial-snapshot-test"), claims,
            new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);
        var discovery = new DiscoveryService(source, store, queue, tracker, claims,
            new DiscoveryOptions(), new RetentionOptions(),
            pushRecovery: recovery);
        await discovery.RunSweepAsync(ct);
        using var inventory = new DashboardInventoryCache(source, TimeProvider.System);
        var query = new RunWorklistQueryService(inventory, tracker, queue, claims, store, TimeProvider.System, discovery);

        var response = await query.GetAsync(0, 10, null, true, ct);

        var summary = Assert.IsType<DiscoverySweepSummary>(response.Discovery);
        Assert.Equal(1, summary.Posted);
        Assert.Equal(1, summary.Unresolved);
        Assert.Equal(1, summary.Failed);
        var row = Assert.Single(summary.Recoveries);
        Assert.Equal("failed", row.Status);
        Assert.Equal(1, row.Posted);
        Assert.Equal(1, row.Unresolved);
        Assert.Equal(0, summary.Enqueued);
        Assert.Empty(response.Items);
        Assert.Single(source.Replies);
        var json = System.Text.Json.JsonSerializer.Serialize(response);
        Assert.DoesNotContain("PrHeadChangedException", json);
        Assert.DoesNotContain("abcdef123456", json);
    }

    [Fact]
    public async Task Worklist_projects_bounded_recovery_rows_without_starting_a_sweep_or_review()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        source.OpenPullRequests = Enumerable.Range(1, 12).Select(id => new PullRequestCandidate(
            new("o", "p", "r", id), source.Pr with { IsDraft = true }, "main", "alice", "Alice")).ToList();
        foreach (var candidate in source.OpenPullRequests)
        {
            Assert.True(claims.TryClaim(candidate.Key, Guid.NewGuid(), out _));
            var runId = Guid.NewGuid();
            store.SeedPushedFixes(candidate.Key, runId,
                [new(0, runId, "key", "commit", "fix", 1, false, false, false, default)]);
            await store.ConfirmPushedFixesAsync(candidate.Key, runId, ct);
        }
        var git = new FakeGitOps();
        var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), "snapshot-test");
        var recovery = new PushedFixRecoveryService(store, source, git, pool, claims,
            new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);
        var discovery = new DiscoveryService(source, store, queue, tracker, claims,
            new DiscoveryOptions(), new RetentionOptions(), clock: clock,
            pushRecovery: recovery);
        using var inventory = new DashboardInventoryCache(source, clock);
        var query = new RunWorklistQueryService(inventory, tracker, queue, claims, store, clock, discovery);
        Assert.Null((await query.GetAsync(0, 10, null, false, ct)).Discovery);
        await discovery.RunSweepAsync(ct);
        source.ThrowOnGetOpenPullRequests = new IOException("reads must not sweep");

        var response = await query.GetAsync(0, 10, null, false, ct);

        var summary = Assert.IsType<DiscoverySweepSummary>(response.Discovery);
        Assert.Equal(clock.GetUtcNow(), summary.CompletedAt);
        Assert.Equal(0, summary.Enqueued);
        Assert.Equal(12, summary.Skipped);
        Assert.Equal(12, summary.Busy);
        Assert.Equal(12, summary.Unresolved);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(0, summary.Posted);
        Assert.Equal(0, summary.Observed);
        Assert.Equal(0, summary.Confirmed);
        Assert.Equal(10, summary.Recoveries.Count);
        Assert.Equal(2, summary.RemainingRecoveries);
        Assert.Equal(Enumerable.Range(1, 10), summary.Recoveries.Select(r => r.Pr.PrId));
        Assert.All(summary.Recoveries, row => Assert.Equal("busy", row.Status));
        Assert.Empty(response.Items);
        Assert.Empty(tracker.Snapshot());
        Assert.Empty(source.Replies);
        Assert.Empty(git.Checkouts);
        var legacyQuery = new RunWorklistQueryService(inventory, tracker, queue, claims, store, clock);
        Assert.Null((await legacyQuery.GetAsync(0, 10, null, false, ct)).Discovery);
    }
}

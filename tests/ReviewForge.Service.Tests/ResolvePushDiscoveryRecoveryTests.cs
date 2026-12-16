using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ResolvePushDiscoveryRecoveryTests
{
    [Fact]
    public async Task Recovery_pages_past_busy_prs_without_requiring_open_inventory()
    {
        var store = new FakeFindingStore();
        var source = new FakePullRequestSource();
        var claims = new InFlightClaims();
        for (var id = 1; id <= 101; id++)
        {
            var pr = new PrKey("o", "p", "r", id);
            Assert.True(claims.TryClaim(pr, Guid.NewGuid(), out _));
            await store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(Guid.NewGuid(), "head", "feature/test",
                ["commit"], [new ResolvePushIntentAction(7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    "commit", "fix(resolve): update", "reply")], "summary", false, DateTimeOffset.UtcNow,
                null, new HashSet<int>(), false), TestContext.Current.CancellationToken);
        }
        var root = Path.Combine(Path.GetTempPath(), "rf-paged-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var git = new FakeGitOps();
            var recovery = new ResolvePushRecoveryService(store, source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, "ReviewForge", "bot@example.test"), new ResolveOptions(),
                NullLogger<ResolvePushRecoveryService>.Instance);

            var results = await recovery.RecoverPendingAsync(4, TestContext.Current.CancellationToken);

            Assert.Equal(101, results.Count);
            Assert.Equal(101, results.Select(r => r.Pr).Distinct().Count());
            Assert.All(results, r => Assert.Equal("busy", r.Status));
            Assert.Empty(source.Replies);
            Assert.Empty(git.PushAttempts);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Discovery_recovers_pending_intent_before_inventory_and_resolve_gates()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-resolve-discovery-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var source = new FakePullRequestSource { OpenPullRequests = [] };
            source.Threads = [new ReviewThread(7, null, ReviewThreadStatus.Active,
                [new ThreadComment("human", "Human", false, "Please fix", DateTimeOffset.UtcNow)])];
            var store = new FakeFindingStore();
            var run = Guid.NewGuid();
            const string commit = "reachable-commit";
            await store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(run, "head-sha", "feature/test",
                [commit],
                [new ResolvePushIntentAction(7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    commit, "fix(resolve): update", "Captured reply.")],
                "Captured summary.", true, DateTimeOffset.UtcNow, null, new HashSet<int>(), false),
                TestContext.Current.CancellationToken);
            var git = new FakeGitOps();
            git.RemoteBranchCommits.Add(commit);
            var claims = new InFlightClaims();
            var queue = new InMemoryReviewQueue();
            var tracker = new RunTracker();
            var recovery = new ResolvePushRecoveryService(store, source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, "ReviewForge", "bot@example.test"), new ResolveOptions { Enabled = false },
                NullLogger<ResolvePushRecoveryService>.Instance);
            var discovery = DiscoveryTestFactory.Create(source, store, queue, tracker, claims,
                new DiscoveryOptions(), new RetentionOptions(), resolveOptions: new ResolveOptions { Enabled = false },
                resolvePushRecovery: recovery);

            var report = await discovery.RunSweepAsync(TestContext.Current.CancellationToken);

            Assert.Equal("completed", Assert.Single(report.ResolvePushRecoveries).Status);
            Assert.Empty(report.Enqueued);
            Assert.Equal(0, report.Candidates);
            Assert.Single(source.Replies);
            Assert.Single(source.GeneralComments);
            Assert.Empty(git.PushAttempts);
            var worklist = await new RunWorklistQueryService(new DashboardInventoryCache(source, TimeProvider.System),
                tracker, queue, claims, store, TimeProvider.System, discovery).GetAsync(0, 10, null, false,
                TestContext.Current.CancellationToken);
            var recoveryRow = Assert.Single(Assert.IsType<DiscoverySweepSummary>(worklist.Discovery).Recoveries);
            Assert.Equal(1, worklist.Discovery!.Confirmed);
            Assert.Equal(2, worklist.Discovery.Posted);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

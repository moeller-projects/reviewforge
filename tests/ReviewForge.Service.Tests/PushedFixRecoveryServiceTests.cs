using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class PushedFixRecoveryServiceTests
{
    [Fact]
    public async Task No_pending_fixes_produces_no_recovery_result_or_claim()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-recovery-empty-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var source = new FakePullRequestSource { ThrowOnGetPullRequest = new IOException("must not fetch") };
            var git = new FakeGitOps();
            var claims = new InFlightClaims();
            var service = new PushedFixRecoveryService(new FakeFindingStore(), source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);

            Assert.Null(await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken));
            Assert.False(claims.IsClaimed(pr));
            Assert.Empty(git.Checkouts);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Discovery_reports_partial_writes_when_later_recovery_operation_fails(bool bookkeepingFails)
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-recovery-partial-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var source = new FakePullRequestSource();
            source.OpenPullRequests = [new(pr, source.Pr with { IsDraft = true }, "main", "alice", "Alice")];
            var store = bookkeepingFails ? new ReplyBookkeepingFailureStore() : new FakeFindingStore();
            var runId = Guid.NewGuid();
            store.SeedPushedFixes(pr, runId,
            [
                new(0, runId, "k1", "abcdef123456", "fix(src): repair", 1, false, false, false, default),
                new(0, runId, "k2", "abcdef123456", "fix(src): repair", 2, false, false, false, default),
            ]);
            await store.ConfirmPushedFixesAsync(pr, runId, TestContext.Current.CancellationToken);
            for (var id = 1; id <= 2; id++)
                source.Threads.Add(new(id, $"k{id}", ReviewThreadStatus.Active, []));
            if (!bookkeepingFails)
                source.AfterReply = (_, _) => source.Pr = source.Pr with { SourceCommitSha = "moved" };
            var git = new FakeGitOps();
            var claims = new InFlightClaims();
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            var recovery = new PushedFixRecoveryService(store, source, git, pool, claims,
                new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);
            var discovery = new DiscoveryService(source, store, new InMemoryReviewQueue(), new RunTracker(), claims,
                new DiscoveryOptions(), new RetentionOptions(), pushRecovery: recovery);

            var report = await discovery.RunSweepAsync(TestContext.Current.CancellationToken);

            var result = Assert.Single(report.Recoveries);
            Assert.Equal("failed", result.Status);
            Assert.Equal(bookkeepingFails ? nameof(IOException) : "PrHeadChangedException", result.Error);
            Assert.Equal(1, result.Outcome.PostedReplies);
            Assert.Equal(0, result.Outcome.ObservedReplies);
            Assert.Equal(0, result.Outcome.ConfirmedIntents);
            Assert.Equal(1, result.Outcome.Unresolved);
            Assert.Equal(!bookkeepingFails, store.PushedFixes[0].ReplyPosted);
            Assert.False(store.PushedFixes[1].ReplyPosted);
            Assert.Single(source.Replies);
            Assert.Equal("draft", Assert.Single(report.Skipped).Reason);
            Assert.Empty(report.Enqueued);
            Assert.Empty(git.Commits);
            Assert.Empty(git.Pushes);
            Assert.False(claims.IsClaimed(pr));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    // Single-use fault: distinguish a successful external reply from failed durable bookkeeping.
    private sealed class ReplyBookkeepingFailureStore : FakeFindingStore
    {
        public override Task MarkPushedFixRepliedAsync(int pushedFixId, CancellationToken ct)
            => Task.FromException(new IOException("reply bookkeeping unavailable"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Busy_claim_is_preserved_and_failed_recovery_releases_its_own_claim(bool busy)
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-recovery-service-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var store = new FakeFindingStore();
            var prior = Guid.NewGuid();
            store.SeedPushedFixes(pr, prior,
                [new(0, prior, "k1", "sha", "fix(src): repair", 7, false, false, false, default)]);
            var source = new FakePullRequestSource { ThrowOnGetPullRequest = new IOException("source unavailable") };
            var git = new FakeGitOps();
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            var claims = new InFlightClaims();
            var holder = Guid.NewGuid();
            if (busy) Assert.True(claims.TryClaim(pr, holder, out _));
            var service = new PushedFixRecoveryService(store, source, git, pool, claims,
                new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);

            var result = Assert.IsType<PrRecovery>(await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken));
            Assert.Equal(busy ? "busy" : "failed", result.Status);
            Assert.Equal(busy ? null : nameof(IOException), result.Error);
            Assert.Equal(1, result.Outcome.Unresolved);
            Assert.Equal(0, result.Outcome.ConfirmedIntents);
            Assert.Equal(0, result.Outcome.PostedReplies);
            Assert.Equal(0, result.Outcome.ObservedReplies);

            Assert.Equal(busy, claims.IsClaimed(pr));
            if (busy) Assert.True(claims.IsHeldBy(pr, holder));
            Assert.False(Assert.Single(store.PushedFixes).Pushed);
            Assert.Empty(source.Replies);
            Assert.Empty(git.Pushes);
            Assert.Empty(Directory.GetDirectories(Path.Combine(root, "private")));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

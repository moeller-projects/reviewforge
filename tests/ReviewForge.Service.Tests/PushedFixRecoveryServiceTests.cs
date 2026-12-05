using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class PushedFixRecoveryServiceTests
{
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
            await store.SavePushedFixesAsync(pr, prior,
                [new(0, prior, "k1", "sha", "fix(src): repair", 7, false, false, false, default)],
                TestContext.Current.CancellationToken);
            var source = new FakePullRequestSource { ThrowOnGetPullRequest = new IOException("source unavailable") };
            var git = new FakeGitOps();
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            var claims = new InFlightClaims();
            var holder = Guid.NewGuid();
            if (busy) Assert.True(claims.TryClaim(pr, holder, out _));
            var service = new PushedFixRecoveryService(store, source, git, pool, claims,
                new PushCredentials(null, null, null), NullLogger<PushedFixRecoveryService>.Instance);

            if (busy)
                await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken);
            else
                await Assert.ThrowsAsync<IOException>(() => service.TryRecoverAsync(pr, TestContext.Current.CancellationToken));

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

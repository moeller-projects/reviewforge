using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ResolvePushRecoveryServiceTests
{
    [Fact]
    public async Task Missing_remote_ancestry_stays_unconfirmed_and_never_replies_or_pushes()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-resolve-push-unknown-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var source = new FakePullRequestSource();
            var store = new FakeFindingStore();
            var run = Guid.NewGuid();
            await store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(run, "head-sha", "feature/test",
                ["missing-commit"],
                [new ResolvePushIntentAction(7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    "missing-commit", "fix(resolve): update", "Captured thread reply.")],
                "Captured resolve summary.", true, DateTimeOffset.UtcNow, null, new HashSet<int>(), false),
                TestContext.Current.CancellationToken);
            var git = new FakeGitOps();
            var claims = new InFlightClaims();
            var service = new ResolvePushRecoveryService(store, source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, "ReviewForge", "bot@example.test"), new ResolveOptions(),
                NullLogger<ResolvePushRecoveryService>.Instance);

            var result = Assert.IsType<ResolvePushPrRecovery>(
                await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken));

            Assert.Equal("unresolved", result.Status);
            Assert.Equal(0, result.Outcome.ConfirmedIntents);
            Assert.Equal(1, result.Outcome.Unresolved);
            Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
            Assert.Empty(source.Replies);
            Assert.Empty(source.GeneralComments);
            Assert.Empty(git.PushAttempts);
            Assert.False(claims.IsClaimed(pr));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Existing_exact_bot_replies_are_observed_even_when_a_human_comment_follows()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-resolve-push-observed-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var run = Guid.NewGuid();
            const string commit = "resolve-commit";
            const string reply = "Captured thread reply.";
            const string summary = "Captured resolve summary.";
            var source = new FakePullRequestSource();
            source.Threads =
            [
                new ReviewThread(7, null, ReviewThreadStatus.Active,
                [
                    new ThreadComment("bot", "ReviewForge", true, reply, DateTimeOffset.UtcNow.AddMinutes(-2)),
                    new ThreadComment("human", "Human", false, "Thanks", DateTimeOffset.UtcNow),
                ]),
                new ReviewThread(8, $"resolve-{run:D}", ReviewThreadStatus.Active,
                    [new ThreadComment("bot", "ReviewForge", true, summary, DateTimeOffset.UtcNow)]),
            ];
            var store = new FakeFindingStore();
            await store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(run, "head-sha", "feature/test",
                [commit],
                [new ResolvePushIntentAction(7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    commit, "fix(resolve): update", reply)],
                summary, true, DateTimeOffset.UtcNow, null, new HashSet<int>(), false),
                TestContext.Current.CancellationToken);
            var git = new FakeGitOps();
            git.RemoteBranchCommits.Add(commit);
            var claims = new InFlightClaims();
            var service = new ResolvePushRecoveryService(store, source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, "ReviewForge", "bot@example.test"), new ResolveOptions(),
                NullLogger<ResolvePushRecoveryService>.Instance);

            var result = Assert.IsType<ResolvePushPrRecovery>(
                await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken));

            Assert.Equal("completed", result.Status);
            Assert.Equal(2, result.Outcome.ObservedReplies);
            Assert.Equal(0, result.Outcome.PostedReplies);
            Assert.Empty(source.Replies);
            Assert.Empty(source.GeneralComments);
            Assert.Contains(7, Assert.Single(store.ResolvePushIntents).RepliedThreadIds);
            Assert.True(store.ResolvePushIntents[0].SummaryPosted);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Reachable_push_intent_recovers_captured_replies_without_push_or_agent_work()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-resolve-push-recovery-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pr = new PrKey("o", "p", "r", 1);
            var source = new FakePullRequestSource();
            source.Threads = [new ReviewThread(7, null, ReviewThreadStatus.Active,
                [new ThreadComment("human", "Human", false, "Please fix", DateTimeOffset.UtcNow)])];
            var store = new FakeFindingStore();
            var run = Guid.NewGuid();
            const string commit = "resolve-commit";
            await store.SaveResolvePushIntentAsync(pr, new ResolvePushIntent(run, "head-sha", "feature/test",
                [commit],
                [new ResolvePushIntentAction(7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    commit, "fix(resolve): update", "Captured thread reply.")],
                "Captured resolve summary.", true, DateTimeOffset.UtcNow, null, new HashSet<int>(), false),
                TestContext.Current.CancellationToken);
            var git = new FakeGitOps();
            git.RemoteBranchCommits.Add(commit);
            var claims = new InFlightClaims();
            var service = new ResolvePushRecoveryService(store, source, git,
                new RepoCheckoutPool(git, new FakeWorkspaceFs(), root), claims,
                new PushCredentials(null, "ReviewForge", "bot@example.test"), new ResolveOptions(),
                NullLogger<ResolvePushRecoveryService>.Instance);

            var recovered = await service.TryRecoverAsync(pr, TestContext.Current.CancellationToken);

            var result = Assert.IsType<ResolvePushPrRecovery>(recovered);
            Assert.Equal("completed", result.Status);
            Assert.Equal(1, result.Outcome.ConfirmedIntents);
            Assert.Equal(2, result.Outcome.PostedReplies);
            Assert.Equal(0, result.Outcome.ObservedReplies);
            Assert.Equal(0, result.Outcome.Unresolved);
            Assert.Equal((7, "Captured thread reply."), Assert.Single(source.Replies));
            Assert.Equal("Captured resolve summary.", Assert.Single(source.GeneralComments));
            var saved = Assert.Single(store.ResolvePushIntents);
            Assert.NotNull(saved.ConfirmedAt);
            Assert.Contains(7, saved.RepliedThreadIds);
            Assert.True(saved.SummaryPosted);
            Assert.Empty(git.PushAttempts);
            Assert.Empty(git.Commits);
            Assert.False(claims.IsClaimed(pr));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

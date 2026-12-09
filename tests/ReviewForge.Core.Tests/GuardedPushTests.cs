using ReviewForge.Core.Commits;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class GuardedPushTests
{
    [Fact]
    public async Task Intent_precedes_push_and_confirmation_uses_independent_token()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        var pr = new PrKey("org", "project", "repo", 1);
        var run = Guid.NewGuid();
        var push = new GuardedPush(git, store);
        var rows = new[] { new PushedFix(0, run, "managed:test", "commit", "subject", 42, false, false, false, default) };
        await push.SaveIntentAsync(pr, run, rows, () => true, TestContext.Current.CancellationToken);
        Assert.False(Assert.Single(store.PushedFixes).Pushed);
        await push.PushAsync(pr, run, "repo", "url", "branch", "head-sha", () => true, TestContext.Current.CancellationToken);
        Assert.True(Assert.Single(store.PushedFixes).Pushed);
        Assert.Single(git.Pushes);
    }

    [Fact]
    public async Task Accepted_push_confirms_even_when_caller_cancels_and_cannot_insert_duplicate_intent()
    {
        var store = new FakeFindingStore();
        using var stop = new CancellationTokenSource();
        var git = new FakeGitOps { AfterPush = () => stop.Cancel() };
        var pr = new PrKey("org", "project", "repo", 1);
        var run = Guid.NewGuid();
        var push = new GuardedPush(git, store);
        var rows = new[] { new PushedFix(0, run, "managed:test", "commit", "subject", 42, false, false, false, default) };
        await push.SaveIntentAsync(pr, run, rows, () => true, stop.Token);
        await push.PushAsync(pr, run, "repo", "url", "branch", "head-sha", () => true, stop.Token);
        Assert.True(Assert.Single(store.PushedFixes).Pushed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => push.SaveIntentAsync(pr, run, rows, () => true, TestContext.Current.CancellationToken));
        Assert.Single(store.PushedFixes);
    }

    [Fact]
    public async Task Recovery_read_failure_is_visible_and_never_discards_intent_or_pushes()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { ThrowOnRemoteBranchCommits = new IOException("transport read failure") };
        var pr = new PrKey("org", "project", "repo", 1);
        var run = Guid.NewGuid();
        var push = new GuardedPush(git, store);
        await push.SaveIntentAsync(pr, run, [new(0, run, "key", "sha", "subject", 42, false, false, false, default)], () => true, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => push.ConfirmReachableAsync(pr, run, "repo", "url", "branch", () => true, TestContext.Current.CancellationToken));
        Assert.False(Assert.Single(store.PushedFixes).Pushed);
        Assert.Empty(git.Pushes);
    }

    [Fact]
    public async Task Ambiguous_push_stays_pending_and_recovery_requires_all_ancestry()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { ThrowOnPush = new IOException("response lost") };
        var pr = new PrKey("org", "project", "repo", 1);
        var run = Guid.NewGuid();
        var push = new GuardedPush(git, store);
        await push.SaveIntentAsync(pr, run, new[] { "one", "two" }.Select(sha => new PushedFix(0, run, sha, sha, "subject", 42, false, false, false, default)).ToArray(), () => true, TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<IOException>(() => push.PushAsync(pr, run, "repo", "url", "branch", "head-sha", () => true, TestContext.Current.CancellationToken));
        git.RemoteTip = "descendant";
        git.RemoteBranchCommits.Add("two");
        Assert.False(await push.ConfirmReachableAsync(pr, run, "repo", "url", "branch", () => true, TestContext.Current.CancellationToken));
        git.RemoteBranchCommits.Add("one");
        Assert.True(await push.ConfirmReachableAsync(pr, run, "repo", "url", "branch", () => true, TestContext.Current.CancellationToken));
        Assert.All(store.PushedFixes, row => Assert.True(row.Pushed));
        Assert.Empty(git.Pushes);
    }
}

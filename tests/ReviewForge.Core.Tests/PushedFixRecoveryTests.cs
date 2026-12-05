using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class PushedFixRecoveryTests
{
    private static readonly PrKey Key = new("o", "p", "r", 1);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Recovery_only_announces_confirmed_fixes_at_a_pinned_head(bool headMoved, bool claimLost)
    {
        var source = new FakePullRequestSource();
        var pinned = source.Pr;
        if (headMoved) source.Pr = pinned with { SourceCommitSha = "new-human-head" };
        source.Threads.Add(new(7, "k1", ReviewThreadStatus.Active,
            [new ThreadComment("bot", "bot", true, "original finding", DateTimeOffset.UtcNow)]));
        var store = new FakeFindingStore();
        store.PushedFixes.Add(new(1, Guid.NewGuid(), "k1", "abcdef123456", "fix(src): repair", 7,
            true, false, false, default));
        using var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = pinned },
            PublishGuard = () => !claimLost,
        };
        var git = new FakeGitOps();
        var recovery = new PushedFixRecovery(git, store, null);
        var action = () => recovery.RecoverAndReplyAsync(ctx, source, NullLogger.Instance, TestContext.Current.CancellationToken);

        if (headMoved)
            await Assert.ThrowsAsync<PrHeadChangedException>(action);
        else if (claimLost)
            await Assert.ThrowsAsync<InvalidOperationException>(action);
        else
            await action();

        Assert.Equal(!headMoved && !claimLost, Assert.Single(store.PushedFixes).ReplyPosted);
        Assert.Equal(headMoved || claimLost ? 0 : 1, source.Replies.Count);
        Assert.Empty(git.Commits);
        Assert.Empty(git.Pushes);
        Assert.Empty(store.Runs);
    }
}

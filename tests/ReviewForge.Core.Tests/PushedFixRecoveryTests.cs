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
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Recovery_distinguishes_posted_observed_and_unconfirmed(bool observed, bool unknown, bool closed)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var runId = Guid.NewGuid();
        var fix = new PushedFix(0, runId, "k1", "abcdef123456", "fix(src): repair", 7,
            false, false, false, default);
        store.SeedPushedFixes(Key, runId, [fix]);
        if (!unknown) await store.ConfirmPushedFixesAsync(Key, runId, TestContext.Current.CancellationToken);
        source.Threads.Add(new(7, "k1", closed ? ReviewThreadStatus.Closed : ReviewThreadStatus.Active,
            [new ThreadComment("bot", "bot", true, observed
                ? FixCommentFormatter.FormatCommittedFixReply(fix.CommitSha, fix.CommitSubject, fix.AiDrafted)
                : "original finding", DateTimeOffset.UtcNow)]));
        using var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = source.Pr },
            Repository = new() { RepoDir = "unused" },
        };
        var outcome = new PushedFixRecoveryOutcome(1);
        var git = new FakeGitOps();

        await new PushedFixRecovery(git, store, null).RecoverAndReplyAsync(ctx, source,
            NullLogger.Instance, TestContext.Current.CancellationToken, outcome);

        Assert.Equal(0, outcome.ConfirmedIntents);
        Assert.Equal(!observed && !unknown ? 1 : 0, outcome.PostedReplies);
        Assert.Equal(observed ? 1 : 0, outcome.ObservedReplies);
        Assert.Equal(unknown ? 1 : 0, outcome.Unresolved);
        Assert.Equal(!observed && !unknown && !closed ? 1 : 0, source.Replies.Count);
        Assert.Equal(!observed && !unknown && closed ? 1 : 0, source.GeneralComments.Count);
        Assert.Empty(git.Commits);
        Assert.Empty(git.Pushes);
    }

    [Fact]
    public async Task Recovery_retains_successful_reply_when_later_head_check_fails()
    {
        var source = new FakePullRequestSource();
        var pinned = source.Pr;
        source.AfterReply = (_, _) => source.Pr = pinned with { SourceCommitSha = "moved" };
        var store = new FakeFindingStore();
        var runId = Guid.NewGuid();
        store.SeedPushedFixes(Key, runId,
        [
            new(0, runId, "k1", "abcdef123456", "fix(src): repair", 1, false, false, false, default),
            new(0, runId, "k2", "abcdef123456", "fix(src): repair", 2, false, false, false, default),
        ]);
        await store.ConfirmPushedFixesAsync(Key, runId, TestContext.Current.CancellationToken);
        for (var id = 1; id <= 2; id++)
            source.Threads.Add(new(id, $"k{id}", ReviewThreadStatus.Active, []));
        using var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = pinned },
        };
        var outcome = new PushedFixRecoveryOutcome(2);

        await Assert.ThrowsAsync<PrHeadChangedException>(() => new PushedFixRecovery(new FakeGitOps(), store, null)
            .RecoverAndReplyAsync(ctx, source, NullLogger.Instance, TestContext.Current.CancellationToken, outcome));

        Assert.Equal(1, outcome.PostedReplies);
        Assert.Equal(1, outcome.Unresolved);
        Assert.True(store.PushedFixes[0].ReplyPosted);
        Assert.False(store.PushedFixes[1].ReplyPosted);
        Assert.Single(source.Replies);
    }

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
        var runId = Guid.NewGuid();
        store.SeedPushedFixes(Key, runId,
            [new(0, runId, "k1", "abcdef123456", "fix(src): repair", 7, false, false, false, default)]);
        await store.ConfirmPushedFixesAsync(Key, runId, TestContext.Current.CancellationToken);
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

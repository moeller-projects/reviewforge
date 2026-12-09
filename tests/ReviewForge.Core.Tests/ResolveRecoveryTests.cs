using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ResolveRecoveryTests
{
    [Theory]
    [InlineData("empty")]
    [InlineData("unknown-push")]
    [InlineData("unknown-reply")]
    [InlineData("canonical-proof")]
    [InlineData("visible-proof")]
    [InlineData("orphan")]
    public async Task Recovery_fences_new_work_and_only_completes_from_authoritative_evidence(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        var pr = new PrKey("org", "project", "repo", 1);
        var run = Guid.NewGuid();
        var store = new FakeFindingStore();
        var source = new FakePullRequestSource();
        var git = new FakeGitOps();
        var body = $"complete immutable body\n<!-- reviewforge-resolve:{run:N} -->";
        using var ctx = new ReviewContext(pr, DateTimeOffset.UtcNow, run)
        {
            Fetch = new FetchOutcome { PullRequest = source.Pr },
            Repository = new RepoPreparation { RepoDir = "unused-recovery-checkout" },
            Resolve = new ResolveState(),
        };
        if (state != "empty")
        {
            await store.SavePushedFixesAsync(pr, run, [new(0, run, "resolve:7", "commit", "subject", 7, false, true, false, default)], ct);
            if (state != "unknown-push") await store.ConfirmPushedFixesAsync(pr, run, ct);
            if (state == "canonical-proof") await store.MarkPushedFixRepliedAsync(Assert.Single(store.PushedFixes).Id, ct);
            if (state != "orphan")
            {
                await store.SaveResolveActionsAsync(pr, run,
                    [new(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "commit", false, DateTimeOffset.UtcNow, body)], ct);
                await store.MarkResolveActionReplyAttemptedAsync(Assert.Single(store.ResolveActions).Id, ct);
            }
            if (state == "visible-proof")
                source.Threads = [new(7, null, ReviewThreadStatus.Active,
                    [new(source.User.Id, "bot", true, body, DateTimeOffset.UtcNow)])];
        }
        var stage = new RecoverResolveStage(source, store, git, false);
        Assert.Equal("recover-resolve", stage.Name);
        if (state is "unknown-push" or "unknown-reply" or "orphan")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, ct));
            Assert.False(ctx.Terminated);
        }
        else
        {
            await stage.ExecuteAsync(ctx, ct);
            Assert.Equal(state != "empty", ctx.Terminated);
            Assert.All(store.ResolveActions, action => Assert.True(action.ReplyPosted));
        }
        Assert.Empty(source.Replies);
        Assert.Empty(git.Commits);
        Assert.Empty(git.Pushes);
    }

    [Fact]
    public async Task Completed_resolve_batch_does_not_block_reply_after_a_thread_action_is_replaced()
    {
        var ct = TestContext.Current.CancellationToken;
        var pr = new PrKey("org", "project", "repo", 1);
        var previousRun = Guid.NewGuid();
        var currentRun = Guid.NewGuid();
        var store = new FakeFindingStore();
        var source = new FakePullRequestSource();
        var previousBody = $"previous fix\n<!-- reviewforge-resolve:{previousRun:N} -->";
        await store.SaveResolveActionsAsync(pr, previousRun,
            [new(0, previousRun, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "old-commit", false, DateTimeOffset.UtcNow, previousBody),
             new(0, previousRun, 8, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "old-commit", false, DateTimeOffset.UtcNow, previousBody)], ct);
        await store.SavePushedFixesAsync(pr, previousRun,
            [new(0, previousRun, "resolve:7", "old-commit", "previous fix", 7, false, true, false, default),
             new(0, previousRun, "resolve:8", "old-commit", "previous fix", 8, false, true, false, default)], ct);
        await store.ConfirmPushedFixesAsync(pr, previousRun, ct);
        foreach (var action in store.ResolveActions.ToArray())
            await store.MarkResolveActionRepliedAsync(action.Id, ct);
        foreach (var row in store.PushedFixes.ToArray())
            await store.MarkPushedFixRepliedAsync(row.Id, ct);

        var currentBody = $"current fix\n<!-- reviewforge-resolve:{currentRun:N} -->";
        await store.SaveResolveActionsAsync(pr, currentRun,
            [new(0, currentRun, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "new-commit", false, DateTimeOffset.UtcNow, currentBody)], ct);
        await store.SavePushedFixesAsync(pr, currentRun,
            [new(0, currentRun, "resolve:7", "new-commit", "current fix", 7, false, true, false, default)], ct);
        await store.ConfirmPushedFixesAsync(pr, currentRun, ct);
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new("human", "Human", false, "Please fix this again", DateTimeOffset.UtcNow)])];
        using var ctx = new ReviewContext(pr, DateTimeOffset.UtcNow, currentRun)
        {
            Fetch = new FetchOutcome { PullRequest = source.Pr, Threads = source.Threads },
            Resolve = new ResolveState(),
        };

        await new ReplyCommentsStage(source, store, false).ExecuteAsync(ctx, ct);

        Assert.Equal((7, currentBody), Assert.Single(source.Replies));
        Assert.All(store.ResolveActions, action => Assert.True(action.ReplyPosted));
        Assert.All(store.PushedFixes, row => Assert.True(row.ReplyPosted));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Recovery_does_not_bypass_draft_or_author_gate(bool draft)
    {
        var ct = TestContext.Current.CancellationToken;
        var pr = new PrKey("org", "project", "repo", 1);
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        await store.SaveResolveActionsAsync(pr, run,
            [new(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.PushFailed, null, false, DateTimeOffset.UtcNow, "failure body")], ct);
        var source = new FakePullRequestSource();
        using var ctx = new ReviewContext(pr, DateTimeOffset.UtcNow)
        {
            Fetch = new FetchOutcome { PullRequest = source.Pr with { IsDraft = draft } },
            Resolve = new ResolveState(),
        };
        await new ResolveGateStage(store, new HashSet<string>()).ExecuteAsync(ctx, ct);
        Assert.True(ctx.Terminated);
        Assert.Equal(draft ? "Draft" : "AuthorNotAllowed", ctx.TerminationReason);
        Assert.Empty(store.Runs);
        Assert.False(await store.IsExecutionFinalizedAsync(ctx.RunId, ct));
    }
}

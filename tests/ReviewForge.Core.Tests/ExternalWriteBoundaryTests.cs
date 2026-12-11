using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ExternalWriteBoundaryTests
{
    private static ReviewContext Context(FakePullRequestSource source) => new(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
    {
        Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User, Threads = source.Threads },
        Repository = new() { RepoDir = "fake-private-checkout" },
        Reasoning = new() { Result = new ReviewResult { Narrative = new(), Findings = [], Uncertainties = [] } },
        Resolve = new ResolveState(),
    };

    private static RichFinding Finding() => new()
    {
        RuleId = "rule", DedupeKey = "key", Title = "title", Description = "detail", Severity = "high",
        Category = "bug", Anchor = new("A.cs", 1, 1),
        AppliedFix = new("key", new("A.cs", 1, 1, "fixed", "fix")),
    };

    [Theory]
    [InlineData("live-fix")]
    [InlineData("suggestion")]
    [InlineData("command")]
    [InlineData("triage")]
    public async Task Loss_during_dedupe_read_prevents_the_next_external_write(string kind)
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new(7, "key", ReviewThreadStatus.Active,
            [new ThreadComment("bot", "bot", true, "old", DateTimeOffset.UtcNow)]));
        var ctx = Context(source);
        var owned = true;
        ctx.PublishGuard = () => owned;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.BeforeGetThreads = async _ => { entered.TrySetResult(); await release.Task; };
        IReviewStage stage = new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance);
        switch (kind)
        {
            case "live-fix": ctx.Validation = ctx.Validation with { AcceptedFindings = [Finding()] }; break;
            case "suggestion": ctx.AutoFix = ctx.AutoFix with
                { AppliedFixes = [new("thread-7", new("A.cs", 1, 1, "fixed", "fix", FixOrigin.LlmCommanded, SourceThreadId: 7))] }; break;
            case "command": ctx.AutoFix = ctx.AutoFix with { FixCommandReplies = [(7, "declined")] }; break;
            case "triage":
                ctx.Reasoning = ctx.Reasoning with { Result = new ReviewResult
                    { Narrative = new() { ThreadActions = [new(7, ThreadActionKind.Resolve, "fixed")] }, Findings = [], Uncertainties = [] } };
                stage = new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance);
                break;
        }
        var executing = stage.ExecuteAsync(ctx, CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        owned = false;
        release.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => executing);
        Assert.Empty(source.Replies);
        Assert.Empty(source.PostedSuggestions);
        Assert.Empty(source.GeneralComments);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Votes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_loss_during_reply_text_save_prevents_reply_and_deduped_status(bool deduped)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var ctx = Context(source);
        var action = new ResolveAction(0, ctx.RunId, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "abcdef123", false, DateTimeOffset.UtcNow);
        await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId, [action], CancellationToken.None);
        if (deduped)
        {
            await new ReplyCommentsStage(source, store, false).ExecuteAsync(ctx, CancellationToken.None);
            var body = Assert.Single(source.Replies).Text;
            source.Replies.Clear();
            source.GeneralComments.Clear();
            source.StatusChanges.Clear();
            ctx.Fetch = ctx.Fetch with { Threads = [new(7, "key", ReviewThreadStatus.Active,
                [new ThreadComment("bot", "bot", true, body, DateTimeOffset.UtcNow)])] };
            await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId, [action], CancellationToken.None);
        }
        var owned = true;
        ctx.PublishGuard = () => owned;
        store.BeforeSaveResolveActions = _ =>
        {
            owned = false;
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReplyCommentsStage(source, store, true).ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Equal(deduped, Assert.Single(store.ResolveActions).ReplyPosted);
    }

    [Fact]
    public async Task Confirmed_resolve_reply_is_recorded_after_cancellation_and_before_status_guard()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var ctx = Context(source);
        ctx.Fetch = ctx.Fetch with { Threads = [new(7, "key", ReviewThreadStatus.Active, [])] };
        await store.SaveResolveActionsAsync(ctx.Pr, ctx.RunId,
            [new(0, ctx.RunId, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "sha", false, DateTimeOffset.UtcNow, "fixed")], CancellationToken.None);
        using var execution = new CancellationTokenSource();
        var owned = true;
        ctx.PublishGuard = () => owned;
        source.AfterReply = (_, _) => { owned = false; execution.Cancel(); };
        store.BeforeMarkResolveActionReplied = token => { Assert.True(token.CanBeCanceled); Assert.NotEqual(execution.Token, token); };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ReplyCommentsStage(source, store, true).ExecuteAsync(ctx, execution.Token));
        Assert.Single(source.Replies);
        Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.GeneralComments);
    }

    [Theory]
    [InlineData("finding")]
    [InlineData("summary")]
    public async Task Started_publication_preserves_evidence_but_starts_no_followup_write(string kind)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        store.BeforeMarkFindingPublished = token => Assert.True(token.CanBeCanceled);
        var ctx = Context(source);
        if (kind == "finding") ctx.Validation = ctx.Validation with { AcceptedFindings = [Finding()] };
        var owned = true;
        ctx.PublishGuard = () => owned;
        source.AfterPost = () => owned = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance).ExecuteAsync(ctx, CancellationToken.None));
        if (kind == "finding")
        {
            var post = Assert.Single(source.PostedFindings);
            Assert.Contains(store.ThreadIdBackfills, row => row.ThreadId == post.ThreadId);
            Assert.Equal(post.ThreadId, ctx.Published.PostedThreadIds["key"]);
            Assert.Empty(source.GeneralComments);
        }
        else Assert.Single(source.GeneralComments);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Votes);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("general")]
    [InlineData("update")]
    [InlineData("summary")]
    public async Task Loss_during_head_read_fences_actual_publication(string kind)
    {
        var source = new FakePullRequestSource();
        var ctx = Context(source);
        var finding = Finding() with { AppliedFix = null };
        if (kind == "general") finding = finding with { Anchor = null };
        if (kind == "update")
        {
            finding.Comparison = new("head-sha", FindingComparisonStatus.Uncertain, [7], "new impact", DateTimeOffset.UtcNow);
            source.Threads.Add(new(7, "key", ReviewThreadStatus.Active,
                [new ThreadComment(source.User.Id, "bot", true, "old", DateTimeOffset.UtcNow)]));
        }
        if (kind != "summary") ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
        var owned = true;
        ctx.PublishGuard = () => owned;
        var reads = 0;
        // Updates have their own final head read after the publication-evidence refresh.
        source.BeforeGetPullRequest = () => { if (++reads == (kind == "update" ? 3 : 1)) owned = false; };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
                .ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.GeneralComments);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Votes);
    }

    [Fact]
    public async Task Loss_after_summary_status_prevents_reviewer_vote()
    {
        var source = new FakePullRequestSource();
        var ctx = Context(source);
        var owned = true;
        ctx.PublishGuard = () => owned;
        source.AfterSetThreadStatus = () => owned = false;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
                .ExecuteAsync(ctx, CancellationToken.None));
        Assert.Single(source.GeneralComments);
        Assert.Single(source.StatusChanges);
        Assert.Empty(source.Votes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmed_pushed_fix_announcement_has_bounded_independent_bookkeeping(bool general)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var ctx = Context(source);
        store.PushedFixes.Add(new(1, Guid.NewGuid(), "key", "abcdef123", "fix: repair", 7, true, false, false, default));
        if (!general) source.Threads.Add(new(7, "key", ReviewThreadStatus.Active, []));
        using var execution = new CancellationTokenSource();
        var owned = true;
        ctx.PublishGuard = () => owned;
        void Lose() { owned = false; execution.Cancel(); }
        source.AfterReply = (_, _) => Lose();
        source.AfterPost = Lose;
        var marked = false;
        store.BeforeMarkPushedFixReplied = token =>
        {
            marked = true;
            Assert.True(token.CanBeCanceled);
            Assert.NotEqual(execution.Token, token);
        };
        await new PushedFixRecovery(new FakeGitOps(), store, null).RecoverAndReplyAsync(
            ctx, source, NullLogger.Instance, execution.Token);
        Assert.True(marked);
        Assert.True(Assert.Single(store.PushedFixes).ReplyPosted);
        Assert.Equal(general ? 0 : 1, source.Replies.Count);
        Assert.Equal(general ? 1 : 0, source.GeneralComments.Count);
    }

    [Fact]
    public async Task Loss_after_resolve_intent_save_prevents_push()
    {
        var ctx = Context(new());
        PrepareResolve(ctx);
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        var owned = true;
        ctx.PublishGuard = () => owned;
        store.BeforeSaveResolveActions = _ => { owned = false; return Task.CompletedTask; };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(git.Pushes);
        Assert.Equal(ResolutionOutcome.PushFailed, Assert.Single(store.ResolveActions).Outcome);
    }

    private static void PrepareResolve(ReviewContext ctx)
    {
        ctx.Resolve!.ResolvableComments = [new(7, new("A.cs", 1, 1), "human", "Human", [], "fix", true)];
        ctx.Resolve.ThreadVerdicts = [new(7, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new(7, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [7] = ResolutionOutcome.Fixed };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resolve_push_audit_survives_execution_cancellation(bool rejected)
    {
        var ctx = Context(new());
        PrepareResolve(ctx);
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        using var execution = new CancellationTokenSource();
        var owned = true;
        ctx.PublishGuard = () => owned;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        git.BeforePush = async _ =>
        {
            entered.SetResult();
            await release.Task;
            if (rejected) throw new PrHeadChangedException("head-sha", "moved");
        };
        var stage = new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single, "bot", "bot@example");
        var executing = stage.ExecuteAsync(ctx, execution.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        owned = false;
        execution.Cancel();
        release.SetResult();
        if (rejected) await Assert.ThrowsAsync<PrHeadChangedException>(() => executing);
        else await executing;
        var action = Assert.Single(store.ResolveActions);
        Assert.Equal(rejected ? ResolutionOutcome.PushFailed : ResolutionOutcome.Fixed, action.Outcome);
        Assert.NotNull(action.CommitSha);
        Assert.Equal(rejected ? 0 : 1, git.Pushes.Count);
    }

    [Fact]
    public async Task Ambiguous_resolve_push_retains_prewrite_intent_and_replay_cannot_push_again()
    {
        var source = new FakePullRequestSource();
        var ctx = Context(source);
        PrepareResolve(ctx);
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        git.BeforePush = _ =>
        {
            var intent = Assert.Single(store.ResolveActions);
            Assert.Equal("PushUnconfirmed", intent.Outcome.ToString());
            Assert.NotNull(intent.CommitSha);
            throw new IOException("response lost after send");
        };
        var stage = new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single, "bot", "bot@example");
        await Assert.ThrowsAsync<IOException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        Assert.Equal("PushUnconfirmed", Assert.Single(store.ResolveActions).Outcome.ToString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        Assert.Single(git.Commits);
        await new ReplyCommentsStage(source, store, true).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(source.Replies);
        Assert.Empty(source.GeneralComments);
        Assert.False(Assert.Single(store.ResolveActions).ReplyPosted);
        source.Threads.Add(new(7, null, ReviewThreadStatus.Active,
            [new ThreadComment(source.Pr.CreatorId!, "Creator", false, "retry this", DateTimeOffset.UtcNow.AddMinutes(1))]));
        var replay = Context(source);
        await new CollectCommentsStage(source, store, new HashSet<string>()).ExecuteAsync(replay, CancellationToken.None);
        Assert.Empty(replay.Resolve!.ResolvableComments);
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(replay, CancellationToken.None));
        Assert.Single(git.Commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loss_at_real_push_preparation_prevents_push(bool resolve)
    {
        var source = new FakePullRequestSource();
        var ctx = Context(source);
        var git = new FakeGitOps();
        var store = new FakeFindingStore();
        var owned = true;
        ctx.PublishGuard = () => owned;
        git.BeforeGetRemoteTip = () => owned = false;
        IReviewStage stage;
        if (resolve)
        {
            PrepareResolve(ctx);
            stage = new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single, "bot", "bot@example");
        }
        else
        {
            var fix = Finding().AppliedFix!;
            fix.AppliedToTree = true;
            ctx.AutoFix = ctx.AutoFix with { AppliedFixes = [fix] };
            stage = new CommitFixesStage(git, store,
                new() { Enabled = true, PublishMode = AutoFixPublishMode.CommitOnHead, CommitAuthorName = "bot", CommitAuthorEmail = "bot@example" },
                NullLogger<CommitFixesStage>.Instance);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        Assert.Single(git.Commits);
        Assert.Empty(git.Pushes);
    }
}

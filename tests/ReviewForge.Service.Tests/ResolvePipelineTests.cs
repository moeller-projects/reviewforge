using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ResolvePipelineTests : IDisposable
{
    private readonly string _Repo = Path.Combine(Path.GetTempPath(), "reviewforge-resolve-e2e-" + Guid.NewGuid().ToString("N"));
    private static readonly PrKey Key = new("org", "project", "repo", 42);

    public ResolvePipelineTests() => Directory.CreateDirectory(_Repo);
    public void Dispose() => Directory.Delete(_Repo, recursive: true);

    [Fact]
    public async Task Resolve_flow_triages_edits_verifies_commits_pushes_and_replies()
    {
        var file = Path.Combine(_Repo, "src", "A.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "return old;\n");
        var source = new FakePullRequestSource { Pr = SourcePr };
        var store = new FakeFindingStore();
        var git = new FakeGitOps {RepoDir = _Repo, LocalHeadSha = "head-sha"};
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("RecordVerdict", new Dictionary<string, object?>
            {
                ["threadId"] = 7, ["verdict"] = "Actionable", ["evidence"] = "src/A.cs:1",
                ["confidence"] = "high", ["category"] = "bug",
            })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["summary"] = "triaged"})),
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
            {
                ["path"] = "src/A.cs",
                ["edits"] = new List<object>
                {
                    new Dictionary<string, object?>
                    {
                        ["fromHash"] = HashLine.Of("return old;"), ["toHash"] = null,
                        ["fromLine"] = null, ["toLine"] = null, ["replacement"] = "return new;",
                    }
                },
            })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "updated the return value."})));

        var runId = Guid.NewGuid();
        var ctx = Context(runId);
        ctx.Resolve = ctx.Resolve! with {ResolvableComments = [Comment(7)]};
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(7, "k7", ReviewThreadStatus.Active,
                    [new ThreadComment("human", "Human", false, "Please update this", DateTimeOffset.UtcNow)],
                    new ThreadAnchor("src/A.cs", 1, 1))
            ],
            ChangedFileManifest = [new ChangedFile("src/A.cs", ChangedFileType.Edit)],
        };

        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat));
        var process = new SuccessfulProcessRunner();
        await new ReviewPipeline([
            new TriageCommentsStage(agent),
            new PlanFixesStage(10, 10),
            new ApplyFixesStage(agent, 4),
            new VerifyBuildStage(process, ["build"], TimeSpan.FromSeconds(1), singleCommit: false),
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single, "ReviewForge", "bot@example.test"),
            new ReplyCommentsStage(source, store, setFixedStatus: true),
        ], NullLogger<ReviewPipeline>.Instance).RunAsync(ctx, CancellationToken.None);

        var action = Assert.Single(store.ResolveActions);
        Assert.Equal(ResolutionOutcome.Fixed, action.Outcome);
        Assert.Equal("fake-0000000000000000000000000000000000000001", action.CommitSha);
        Assert.True(action.ReplyPosted);
        Assert.Contains((7, ReviewThreadStatus.Fixed), source.StatusChanges);
        Assert.Contains("Commit:", Assert.Single(source.GeneralComments));
        Assert.Equal(("feature/test", "head-sha"), Assert.Single(git.Pushes));
        Assert.Equal("return new;\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Resolve_reply_reconciles_durable_action_after_crash_before_reply()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var runId = Guid.NewGuid();
        const string sha = "fake-0000000000000000000000000000000000000001";
        await store.SaveResolveActionsAsync(Key, runId,
            [new ResolveAction(0, runId, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, sha, false, DateTimeOffset.UtcNow)],
            CancellationToken.None);
        var ctx = Context(runId);
        ctx.Resolve = ctx.Resolve! with
        {
            ThreadVerdicts = [new ThreadVerdict(7, TriageVerdict.Actionable, "src/A.cs:1", "high")],
            AppliedResolutions = [new AppliedResolution(7, "updated the return value.", ["src/A.cs"], sha, "fix(resolve): update return value")],
        };
        var body = CommentFormatter.WithBotPreamble($"Fixed in {sha[..7]} — fix(resolve): update return value. ");
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(7, null, ReviewThreadStatus.Active,
                    [new ThreadComment("bot", "reviewforge", true, body, DateTimeOffset.UtcNow)])
            ],
        };

        await new ReplyCommentsStage(source, store, setFixedStatus: true).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(source.Replies);
        Assert.DoesNotContain(source.StatusChanges, change => change.Item1 == 7);
        Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Managed_reply_disconnect_never_blindly_reposts(bool visible)
    {
        var source = new FakePullRequestSource { Pr = SourcePr, RetainPublicationEvidence = visible };
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var body = $"durable body\n<!-- reviewforge-resolve:{run:N} -->";
        await store.SaveResolveActionsAsync(Key, run,
            [new(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.PushFailed, null, false, DateTimeOffset.UtcNow, body)], CancellationToken.None);
        source.Threads = [new(7, null, ReviewThreadStatus.Active, [])];
        source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        var stage = new ReplyCommentsStage(source, store, false);
        await Assert.ThrowsAsync<IOException>(() => stage.ExecuteAsync(Context(run), CancellationToken.None));
        source.AfterReply = null;
        if (visible) await stage.ExecuteAsync(Context(Guid.NewGuid()), CancellationToken.None);
        else await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(Context(Guid.NewGuid()), CancellationToken.None));
        Assert.Single(source.Replies);
        Assert.Equal(visible, Assert.Single(store.ResolveActions).ReplyPosted);
    }

    [Theory]
    [InlineData("store")]
    [InlineData("lease")]
    [InlineData("head")]
    public async Task Managed_reply_is_fenced_before_host_write(string failure)
    {
        var source = new FakePullRequestSource { Pr = SourcePr };
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var body = $"durable body\n<!-- reviewforge-resolve:{run:N} -->";
        await store.SaveResolveActionsAsync(Key, run,
            [new(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.PushFailed, null, false, DateTimeOffset.UtcNow, body)], CancellationToken.None);
        var held = true;
        store.ThrowOnResolveReplyAttempt = failure == "store";
        store.AfterResolveReplyAttempt = () =>
        {
            if (failure == "lease") held = false;
            if (failure == "head") source.Pr = source.Pr with { SourceCommitSha = "moved" };
        };
        var ctx = Context(run);
        ctx.PublishGuard = () => held;
        await Assert.ThrowsAnyAsync<Exception>(() => new ReplyCommentsStage(source, store, false).ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(source.Replies);
        Assert.False(Assert.Single(store.ResolveActions).ReplyPosted);
        Assert.Equal(failure != "store", Assert.Single(store.ResolveActions).ReplyAttempted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Ordinary_pipeline_recovers_before_new_work_even_without_comments(bool originalRun, bool newComment)
    {
        var source = new FakePullRequestSource { Pr = SourcePr, RetainPublicationEvidence = true,
            Threads = [new(7, null, ReviewThreadStatus.Active, [])] };
        if (newComment) source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new("creator-1", "PR Author", false, "/resolve", DateTimeOffset.UtcNow)], new("src/A.cs", 1, 1))];
        var store = new FakeFindingStore();
        var git = new FakeGitOps { RepoDir = _Repo, LocalHeadSha = "head-sha" };
        var run = Guid.NewGuid();
        var body = $"durable fix\n<!-- reviewforge-resolve:{run:N} -->";
        await store.SaveResolveActionsAsync(Key, run,
            [new(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "commit", false, DateTimeOffset.UtcNow, body)], CancellationToken.None);
        await store.SavePushedFixesAsync(Key, run, [new(0, run, "resolve:7", "commit", "subject", 7, false, true, false, default)], CancellationToken.None);
        git.RemoteBranchCommits.Add("commit");
        var retry = originalRun ? run : Guid.NewGuid();
        var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow, retry) { PublishGuard = () => true };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("recovery must not call a model") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Repo,
            resolve: new ResolveOptions { Enabled = true, AllowedAuthors = ["creator-1"], RequireCommand = true });
        var request = new ReviewRequest(retry, Key, DateTimeOffset.UtcNow, Kind: RunKind.Resolve, HeadSha: "old-pinned-head");
        source.AfterReply = (_, _) => throw new IOException("reply accepted before disconnect");
        using (var first = new ReviewContext(Key, DateTimeOffset.UtcNow, run) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Resolve, request with { RunId = run }, first)
                .RunAsync(first, CancellationToken.None));
        Assert.True(Assert.Single(store.ResolveActions).ReplyAttempted);
        Assert.False(Assert.Single(store.ResolveActions).ReplyPosted);
        source.AfterReply = null;
        await builder.Build(RunKind.Resolve, request, ctx).RunAsync(ctx, CancellationToken.None);
        Assert.Contains(nameof(StageId.RecoverResolve), ctx.PlannedStages);
        Assert.DoesNotContain(ctx.StageExecutions, stage => stage.Stage == nameof(StageId.TriageComments));
        Assert.Empty(store.Runs);
        Assert.False(await store.IsExecutionFinalizedAsync(retry, CancellationToken.None));
        ctx.Dispose();
        Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
        Assert.True(Assert.Single(store.PushedFixes).Pushed);
        Assert.Single(source.Replies);
        Assert.Empty(git.Commits);
        Assert.Empty(git.Pushes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Rejected_push_pipeline_retry_uses_atomic_durable_outcome(bool sameRun, bool rolledBack)
    {
        var source = new FakePullRequestSource { Pr = SourcePr, RetainPublicationEvidence = true,
            Threads = [new(7, null, ReviewThreadStatus.Active, [])] };
        var store = new FakeFindingStore();
        var git = new FakeGitOps { RepoDir = _Repo, LocalHeadSha = "head-sha", RemoteTip = "moved" };
        var run = Guid.NewGuid();
        using var first = Context(run);
        first.Resolve = first.Resolve! with
        {
            ResolvableComments = [Comment(7)],
            ThreadVerdicts = [new(7, TriageVerdict.Actionable, "evidence", "high")],
            AppliedResolutions = [new(7, "fixed", ["src/A.cs"])],
            ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [7] = ResolutionOutcome.Fixed }
        };
        if (rolledBack) store.BeforeRejectedResolveAbandon = () => throw new IOException("rejection transaction interrupted");
        else store.AfterResolveActionsSave = () =>
        {
            if (store.ResolveActions.Any(a => a.Outcome == ResolutionOutcome.PushFailed)) throw new IOException("committed response lost");
        };
        await Assert.ThrowsAsync<PrHeadChangedException>(() => new ResolveCommitPushStage(git, store,
            ResolveCommitGranularity.Single, "Bot", "bot@example").ExecuteAsync(first, CancellationToken.None));
        var durable = Assert.Single(store.ResolveActions);
        Assert.Equal(rolledBack ? ResolutionOutcome.Fixed : ResolutionOutcome.PushFailed, durable.Outcome);
        Assert.Equal(rolledBack ? 1 : 0, store.PushedFixes.Count);
        store.BeforeRejectedResolveAbandon = null;
        store.AfterResolveActionsSave = null;
        var retry = sameRun ? run : Guid.NewGuid();
        using var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow, retry) { PublishGuard = () => true };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("no model on recovery") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Repo,
            resolve: new ResolveOptions { Enabled = true, AllowedAuthors = ["creator-1"], RequireCommand = true });
        var request = new ReviewRequest(retry, Key, DateTimeOffset.UtcNow, Kind: RunKind.Resolve);
        if (rolledBack)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => builder.Build(RunKind.Resolve, request, ctx).RunAsync(ctx, CancellationToken.None));
            Assert.Empty(source.Replies);
            Assert.Single(store.PushedFixes);
            Assert.Equal(durable, Assert.Single(store.ResolveActions));
        }
        else
        {
            source.AfterReply = (_, _) => throw new IOException("failure reply accepted then disconnected");
            using (var attempt = new ReviewContext(Key, DateTimeOffset.UtcNow, retry) { PublishGuard = () => true })
                await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Resolve, request, attempt).RunAsync(attempt, CancellationToken.None));
            source.AfterReply = null;
            await builder.Build(RunKind.Resolve, request, ctx).RunAsync(ctx, CancellationToken.None);
            Assert.True(ctx.Terminated);
            Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
            Assert.Equal(durable.ReplyText, Assert.Single(source.Replies).Text);
            Assert.Empty(store.PushedFixes);
        }
        Assert.DoesNotContain(ctx.StageExecutions, stage => stage.Stage == nameof(StageId.TriageComments));
        Assert.Empty(store.Runs);
        Assert.False(await store.IsExecutionFinalizedAsync(retry, CancellationToken.None));
        Assert.Single(git.Commits);
        Assert.Empty(git.Pushes);
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData("save-failed")]
    [InlineData("crash-before-save")]
    [InlineData("saved-disconnected")]
    [InlineData("read-failed")]
    public async Task Ordinary_pipeline_recovers_absent_intent_but_never_reinterprets_unknown(string failure)
    {
        var source = new FakePullRequestSource { Pr = SourcePr, RetainPublicationEvidence = true,
            Threads = [new(7, null, ReviewThreadStatus.Active, [])] };
        var store = new FakeFindingStore();
        var git = new FakeGitOps { RepoDir = _Repo, LocalHeadSha = "head-sha" };
        var run = Guid.NewGuid();
        using var first = Context(run);
        first.Resolve = first.Resolve! with
        {
            ResolvableComments = [Comment(7)],
            ThreadVerdicts = [new(7, TriageVerdict.Actionable, "evidence", "high")],
            AppliedResolutions = [new(7, "fixed", ["src/A.cs"])],
            ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [7] = ResolutionOutcome.Fixed }
        };
        if (failure == "crash-before-save")
            await store.SaveResolveActionsAsync(Key, run, [new(0, run, 7, TriageVerdict.Actionable,
                ResolutionOutcome.Fixed, "local", false, DateTimeOffset.UtcNow,
                $"success body\n<!-- reviewforge-resolve:{run:N} -->")], CancellationToken.None);
        else
        {
            store.ThrowOnPushedFixSave = failure != "saved-disconnected";
            store.AfterSavePushedIntent = () => throw new IOException("saved, disconnected");
            if (failure == "read-failed") store.AfterResolveActionsSave = () => store.ThrowOnPushedFixRead = true;
            await Assert.ThrowsAsync<IOException>(() => new ResolveCommitPushStage(git, store,
                ResolveCommitGranularity.Single, "Bot", "bot@example").ExecuteAsync(first, CancellationToken.None));
        }
        var commits = git.Commits.Count;
        var retry = Guid.NewGuid();
        using var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow, retry) { PublishGuard = () => true };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("no new model") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Repo,
            resolve: new ResolveOptions { Enabled = true, AllowedAuthors = ["creator-1"], RequireCommand = true });
        var pipeline = builder.Build(RunKind.Resolve, new(retry, Key, DateTimeOffset.UtcNow, Kind: RunKind.Resolve), ctx);
        if (failure is "saved-disconnected" or "read-failed")
        {
            await Assert.ThrowsAnyAsync<Exception>(() => pipeline.RunAsync(ctx, CancellationToken.None));
            Assert.Equal(ResolutionOutcome.Fixed, Assert.Single(store.ResolveActions).Outcome);
            Assert.Empty(source.Replies);
            Assert.False(Assert.Single(store.ResolveActions).ReplyAttempted);
        }
        else
        {
            await pipeline.RunAsync(ctx, CancellationToken.None);
            Assert.True(ctx.Terminated);
            var action = Assert.Single(store.ResolveActions);
            Assert.Equal(run, action.RunId);
            Assert.Equal(ResolutionOutcome.PushFailed, action.Outcome);
            Assert.True(action.ReplyPosted);
            Assert.True(action.ReplyAttempted);
            Assert.DoesNotContain("Fixed in", Assert.Single(source.Replies).Text);
        }
        Assert.DoesNotContain(ctx.StageExecutions, stage => stage.Stage == nameof(StageId.TriageComments));
        Assert.Empty(store.Runs);
        Assert.False(await store.IsExecutionFinalizedAsync(retry, CancellationToken.None));
        Assert.Equal(commits, git.Commits.Count);
        Assert.Empty(git.Pushes);
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData("attempted")]
    [InlineData("replied")]
    [InlineData("legacy")]
    [InlineData("mismatch")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("invalid-confirmation")]
    public async Task Missing_or_corrupt_intent_never_reclassifies_ineligible_actions(string state)
    {
        var source = new FakePullRequestSource { Pr = SourcePr };
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var action = new ResolveAction(0, run, 7, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "local", false,
            DateTimeOffset.UtcNow, state == "legacy" ? "legacy body" : $"fixed body\n<!-- reviewforge-resolve:{run:N} -->");
        await store.SaveResolveActionsAsync(Key, run, [action], CancellationToken.None);
        var saved = Assert.Single(store.ResolveActions);
        if (state == "attempted") await store.MarkResolveActionReplyAttemptedAsync(saved.Id, CancellationToken.None);
        if (state == "replied") await store.MarkResolveActionRepliedAsync(saved.Id, CancellationToken.None);
        if (state is "mismatch" or "duplicate")
        {
            var row = new PushedFix(0, run, "resolve:7", state == "mismatch" ? "different" : "local", "subject", 7, false, true, false, default);
            await store.SavePushedFixesAsync(Key, run, state == "duplicate" ? [row, row] : [row], CancellationToken.None);
        }
        if (state == "invalid-confirmation")
        {
            await store.SavePushedFixesAsync(Key, run, [new(0, run, "resolve:7", "local", "subject", 7, false, true, false, default)], CancellationToken.None);
            await store.MarkPushedFixRepliedAsync(Assert.Single(store.PushedFixes).Id, CancellationToken.None);
        }
        if (state == "partial")
        {
            await store.SaveResolveActionsAsync(Key, run, [action with { ThreadId = 8 }], CancellationToken.None);
            await store.SavePushedFixesAsync(Key, run, [new(0, run, "resolve:7", "local", "subject", 7, false, true, false, default)], CancellationToken.None);
        }
        using var ctx = Context(Guid.NewGuid());
        var stage = new ReplyCommentsStage(source, store, false);
        if (state is "mismatch" or "partial" or "duplicate" or "invalid-confirmation")
            await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        else await stage.ExecuteAsync(ctx, CancellationToken.None);
        // Legacy outcomes retain their pre-existing publication behavior, never inferred no-push failure.
        Assert.All(store.ResolveActions, current => Assert.Equal(ResolutionOutcome.Fixed, current.Outcome));
        Assert.Equal(state == "legacy" ? 1 : 0, source.Replies.Count);
    }

    [Fact]
    public async Task Failure_summary_does_not_report_preserved_local_commit_as_published()
    {
        var source = new FakePullRequestSource { Pr = SourcePr };
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        await store.SaveResolveActionsAsync(Key, run, [new(0, run, 7, TriageVerdict.Actionable,
            ResolutionOutcome.PushFailed, "local-only", false, DateTimeOffset.UtcNow,
            $"not published\n<!-- reviewforge-resolve:{run:N} -->")], CancellationToken.None);
        using var ctx = Context(run);
        await new ReplyCommentsStage(source, store, false).ExecuteAsync(ctx, CancellationToken.None);
        var summary = Assert.Single(source.GeneralComments);
        Assert.DoesNotContain("local-o", summary);
        Assert.DoesNotContain("Commit:", summary);
        Assert.Equal("local-only", Assert.Single(store.ResolveActions).CommitSha);
    }

    private ReviewContext Context(Guid runId)
    {
        var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow, runId)
        {
            Fetch = new FetchOutcome {PullRequest = SourcePr},
            Repository = new RepoPreparation {RepoDir = _Repo},
            RunKind = RunKind.Resolve,
            Resolve = new ResolveState(),
        };
        ctx.RepoLease = new ReviewForge.Core.Workspaces.RepoCheckout(_Repo, ctx.Repository, runId, Key.RepositoryId);
        return ctx;
    }

    private static PullRequest SourcePr => new(42, "Resolve", null, "head-sha", "base-sha", "https://clone", false,
        "creator-1", "PR Author", "refs/heads/feature/test");

    private static ResolvableComment Comment(int id)
        => new(id, new ThreadAnchor("src/A.cs", 1, 1), "creator-1", "PR Author", [], "Please update this", true);

    private sealed class SuccessfulProcessRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(IReadOnlyList<string> argv, string? workingDirectory, TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ProcessRunResult(0, "verified", "", false));
    }
}

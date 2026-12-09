using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ResolveStageBoundaryTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-resolve-stage-" + Guid.NewGuid().ToString("N"));
    private static readonly PrKey Key = new("o", "p", "r", 1);

    public ResolveStageBoundaryTests() => Directory.CreateDirectory(_Root);
    public void Dispose() => Directory.Delete(_Root, true);

    private ReviewContext Context(Guid? runId = null)
    {
        runId ??= Guid.NewGuid();
        var ctx = new ReviewContext(Key, DateTimeOffset.UtcNow, runId)
        {
            Repository = new RepoPreparation {RepoDir = _Root},
            Fetch = new FetchOutcome
            {
                PullRequest = new PullRequest(1, "title", null, "head-sha", "base", "https://clone", false, "creator", "Creator", "refs/heads/feature"),
            },
            Resolve = new ResolveState(),
        };
        ctx.RepoLease = new ReviewForge.Core.Workspaces.RepoCheckout(_Root, ctx.Repository, ctx.RunId, Key.RepositoryId);
        return ctx;
    }

    private static ResolvableComment Comment(int id, bool allowed = true, ThreadAnchor? anchor = null)
        => new(id, anchor ?? new ThreadAnchor("src/A.cs", 1, 1), "human", "Human", [], "please fix", allowed);

    [Fact]
    public async Task Triage_batches_and_fix_passes_run_as_independent_agent_calls()
    {
        // Framework persistence annotates responses with local conversation state. Each
        // scripted provider turn needs a fresh response, as a real transport would return.
        static ChatResponse Done(string parameter) => ScriptedChatClient.FunctionCalls(
            ("TaskDone", new Dictionary<string, object?> { [parameter] = "done" }));
        var script = new ScriptedChatClient(
            Done("summary"), Done("summary"), Done("reviewSummary"), Done("reviewSummary"));
        var agent = new NativeReviewAgent(new FakeChatClientFactory(script));
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1, true, new ThreadAnchor("src/A.cs", 1, 1)), Comment(2, true, new ThreadAnchor("src/B.cs", 1, 1))];
        await new TriageCommentsStage(agent, batchSize: 1).ExecuteAsync(ctx, CancellationToken.None);
        ctx.Resolve.ResolvePlan = new ResolvePlan([
            new PlannedFix(1, new ThreadAnchor("A.cs", 1, 1), "fix", "A.cs:1", ["A.cs"]),
            new PlannedFix(2, new ThreadAnchor("B.cs", 1, 1), "fix", "B.cs:1", ["B.cs"])], new HashSet<string> { "A.cs", "B.cs" }, []);
        await new ApplyFixesStage(agent, 2).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(4, script.Calls);
    }

    [Fact]
    public async Task Fix_pass_cannot_edit_a_file_outside_its_planned_writable_set()
    {
        var aPath = Path.Combine(_Root, "A.cs");
        var bPath = Path.Combine(_Root, "B.cs");
        File.WriteAllText(aPath, "alpha\n");
        File.WriteAllText(bPath, "bravo\n");
        // Fix 1 is authorized for A.cs only; an edit to B.cs must be refused at the editor boundary.
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
            {
                ["path"] = "B.cs",
                ["edits"] = new[] { new LineEdit(HashLine.Of("bravo"), null, null, null, "bravo-changed") },
            })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "done" })));
        var ctx = Context();
        ctx.RunKind = RunKind.Resolve;
        ctx.Resolve!.ResolvePlan = new ResolvePlan(
            [new PlannedFix(1, new ThreadAnchor("A.cs", 1, 1), "fix", "A.cs:1", ["A.cs"])],
            new HashSet<string> { "A.cs" }, []);

        await new ApplyFixesStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), 5)
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal("bravo\n", File.ReadAllText(bPath)); // out-of-set edit refused, no disk write
        Assert.Equal("alpha\n", File.ReadAllText(aPath));
        Assert.Empty(ctx.Resolve!.AppliedResolutions);
    }

    [Fact]
    public async Task Triage_normalizes_duplicate_missing_unknown_and_evidence_less_pushback()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(
            ("RecordVerdict", new Dictionary<string, object?> {["threadId"] = 1, ["verdict"] = "NonIssue", ["evidence"] = "no citation", ["confidence"] = "high"}),
            ("RecordVerdict", new Dictionary<string, object?> {["threadId"] = 1, ["verdict"] = "Actionable", ["evidence"] = "A.cs:1", ["confidence"] = "high"}),
            ("RecordVerdict", new Dictionary<string, object?> {["threadId"] = 999, ["verdict"] = "Actionable", ["evidence"] = "A.cs:1", ["confidence"] = "high"}),
            ("TaskDone", new Dictionary<string, object?> {["summary"] = "triaged"})));
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1), Comment(2)];
        ctx.RunKind = RunKind.Resolve;

        await new TriageCommentsStage(new NativeReviewAgent(new FakeChatClientFactory(chat))).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, ctx.Resolve!.ThreadVerdicts.Count);
        Assert.Equal(TriageVerdict.OutOfScope, ctx.Resolve!.ThreadVerdicts[0].Verdict);
        Assert.Equal("duplicate verdict", ctx.Resolve!.ThreadVerdicts[0].Evidence);
        Assert.Equal(TriageVerdict.OutOfScope, ctx.Resolve!.ThreadVerdicts[1].Verdict);
        Assert.DoesNotContain(ctx.Resolve!.ThreadVerdicts, v => v.ThreadId == 999);
    }

    [Fact]
    public async Task Triage_downgrades_evidence_less_already_fixed_and_accepts_file_line_evidence()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(
            ("RecordVerdict", new Dictionary<string, object?> {["threadId"] = 1, ["verdict"] = "AlreadyFixed", ["evidence"] = "current code is fine", ["confidence"] = "medium"}),
            ("RecordVerdict", new Dictionary<string, object?> {["threadId"] = 2, ["verdict"] = "NonIssue", ["evidence"] = "src/A.cs:12 contradicts this", ["confidence"] = "high"}),
            ("TaskDone", new Dictionary<string, object?> {["summary"] = "done"})));
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1), Comment(2)];

        await new TriageCommentsStage(new NativeReviewAgent(new FakeChatClientFactory(chat))).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(TriageVerdict.OutOfScope, ctx.Resolve!.ThreadVerdicts[0].Verdict);
        Assert.Equal("evidence did not include a file:line citation", ctx.Resolve!.ThreadVerdicts[0].Evidence);
        Assert.Equal(TriageVerdict.NonIssue, ctx.Resolve!.ThreadVerdicts[1].Verdict);
    }

    [Fact]
    public async Task Apply_fixes_reverts_edits_when_task_done_is_missing_and_declines_cluster()
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old\n");
        var hash = HashLine.Of("old");
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(
            ("EditFile", new Dictionary<string, object?> {["path"] = "A.cs", ["edits"] = new[] {new LineEdit(hash, null, null, null, "new")}})));
        var ctx = Context();
        ctx.Resolve!.ResolvePlan = new ResolvePlan([new PlannedFix(1, new ThreadAnchor("A.cs", 1, 1), "fix", "A.cs:1", ["A.cs"])], new HashSet<string> {"A.cs"}, []);
        ctx.RunKind = RunKind.Resolve;

        await new ApplyFixesStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), 2).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal("old\n", File.ReadAllText(path));
        Assert.Equal(ResolutionOutcome.AgentDeclined, ctx.Resolve!.ResolutionOutcomes[1]);
        Assert.Contains("did not complete task_done", ctx.Resolve!.ResolutionDetails[1]);
        Assert.Empty(ctx.Resolve!.AppliedResolutions);
    }

    [Fact]
    public async Task Apply_provider_failure_after_edit_restores_exact_original_bytes()
    {
        var path = Path.Combine(_Root, "A.cs");
        var original = System.Text.Encoding.UTF8.GetPreamble()
            .Concat(System.Text.Encoding.UTF8.GetBytes("old\r\n")).ToArray();
        File.WriteAllBytes(path, original);
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(
            ("EditFile", new Dictionary<string, object?> { ["path"] = "A.cs",
                ["edits"] = new[] { new LineEdit(null, null, 1, 1, "new") } })))
        { ThrowOnResponse = new InvalidOperationException("provider failed"), ThrowOnResponseAfterCalls = 1 };
        var ctx = Context();
        ctx.Resolve!.ResolvePlan = new ResolvePlan(
            [new PlannedFix(1, new ThreadAnchor("A.cs", 1, 1), "fix", "A.cs:1", ["A.cs"])],
            new HashSet<string> { "A.cs" }, []);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ApplyFixesStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), 5)
                .ExecuteAsync(ctx, CancellationToken.None));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Empty(ctx.Resolve.AppliedResolutions);
    }

    [Fact]
    public async Task Verify_failure_reverts_files_and_single_commit_downgrades_survivors()
    {
        var first = Path.Combine(_Root, "A.cs");
        var second = Path.Combine(_Root, "B.cs");
        File.WriteAllText(first, "a\n");
        File.WriteAllText(second, "b\n");
        var e1 = new HashLineEditor(new RepoPathGuard(_Root), new HashSet<string> {"A.cs"});
        var e2 = new HashLineEditor(new RepoPathGuard(_Root), new HashSet<string> {"B.cs"});
        e1.EditFile("A.cs", [new LineEdit(HashLine.Of("a"), null, null, null, "A")]);
        e2.EditFile("B.cs", [new LineEdit(HashLine.Of("b"), null, null, null, "B")]);
        var ctx = Context();
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "a", ["A.cs"]), new AppliedResolution(2, "b", ["B.cs"])];
        ctx.Resolve!.ResolutionEditors = new Dictionary<int, HashLineEditor> {[1] = e1, [2] = e2};
        ctx.Resolve!.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> {[1] = ResolutionOutcome.Fixed, [2] = ResolutionOutcome.Fixed};
        ctx.Resolve!.ResolutionDetails = new Dictionary<int, string>();

        await new VerifyBuildStage(new ProcessRunner(false), ["build"], TimeSpan.FromSeconds(1), singleCommit: true).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.Resolve!.AppliedResolutions);
        Assert.Equal(ResolutionOutcome.VerifyFailed, ctx.Resolve!.ResolutionOutcomes[1]);
        Assert.Equal(ResolutionOutcome.VerifyFailed, ctx.Resolve!.ResolutionOutcomes[2]);
        Assert.Equal("a\n", File.ReadAllText(first));
        Assert.Equal("b\n", File.ReadAllText(second));
    }

    [Theory]
    [InlineData(ResolveCommitGranularity.Single)]
    [InlineData(ResolveCommitGranularity.PerThread)]
    public async Task Ordinary_resolve_preserves_grouped_files_and_its_own_commit_messages(ResolveCommitGranularity granularity)
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1), Comment(2), Comment(3)];
        ctx.Resolve.ThreadVerdicts = [new(1, TriageVerdict.Actionable, "evidence", "high", "docs"),
            new(2, TriageVerdict.Actionable, "evidence2", "high"), new(3, TriageVerdict.Actionable, "evidence3", "high")];
        ctx.Resolve.AppliedResolutions = [new(1, "document behavior", ["A.cs"]), new(2, "second fix", ["A.cs"]), new(3, "third fix", ["B.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed, [2] = ResolutionOutcome.Fixed, [3] = ResolutionOutcome.Fixed };
        git.BeforePush = () => Assert.Equal(3, store.PushedFixes.Count);
        await new ResolveCommitPushStage(git, store, granularity, "Resolve Bot", "resolve@example").ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(granularity == ResolveCommitGranularity.Single ? 1 : 2, git.Commits.Count);
        var related = granularity == ResolveCommitGranularity.Single ? new[] { 1, 2, 3 } : new[] { 1, 2 };
        Assert.Equal(ReviewForge.Core.Commits.ConventionalCommitBuilder.BuildResolve(ctx.RunId, Key.PrId, 1, "docs", "A.cs",
            "document behavior", "evidence", related), git.Commits[0].Message);
        Assert.Equal(new[] { "A.cs", "B.cs" }, git.Commits.SelectMany(commit => commit.Paths!).Order().ToArray());
        Assert.All(git.CommitAuthors, author => Assert.Equal(("Resolve Bot", "resolve@example"), author));
        Assert.All(store.PushedFixes, row => Assert.True(row.Pushed));
        Assert.All(store.ResolveActions, action => Assert.Contains("Fixed in", action.ReplyText));
    }

    [Fact]
    public async Task Ordinary_resolve_recovers_canonical_push_before_specific_reply_and_never_uses_legacy_reply()
    {
        var store = new FakeFindingStore();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true };
        source.Threads = [new(1, null, ReviewThreadStatus.Active,
            [new("human", "human", false, "please fix", DateTimeOffset.UtcNow)], new("A.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", AfterPush = () => throw new IOException("accepted then disconnected") };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };
        git.BeforePush = () =>
        {
            Assert.False(Assert.Single(store.PushedFixes).Pushed);
            Assert.Contains("Fixed in", Assert.Single(store.ResolveActions).ReplyText);
        };
        await Assert.ThrowsAsync<IOException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single,
            "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        await new ReplyCommentsStage(source, store, false, git: git).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(source.Replies);
        Assert.Empty(source.GeneralComments);
        git.RemoteTip = "descendant";
        git.RemoteBranchCommits.Add(Assert.Single(store.PushedFixes).CommitSha);
        await new ReplyCommentsStage(source, store, false, git: git).ExecuteAsync(ctx, CancellationToken.None);
        Assert.True(Assert.Single(store.PushedFixes).Pushed);
        Assert.True(Assert.Single(store.PushedFixes).ReplyPosted);
        Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
        Assert.Equal(Assert.Single(store.ResolveActions).ReplyText, Assert.Single(source.Replies).Text);
        Assert.Single(git.Commits);
        Assert.Single(git.Pushes);
    }

    [Fact]
    public async Task Resolve_ambiguous_push_retains_canonical_intent_and_complete_success_reply()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { ThrowOnPush = new IOException("lost response"), LocalHeadSha = "head-sha" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };
        await Assert.ThrowsAsync<IOException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.Single,
            "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.False(Assert.Single(store.PushedFixes).Pushed);
        var action = Assert.Single(store.ResolveActions);
        Assert.Equal(ResolutionOutcome.Fixed, action.Outcome);
        Assert.Contains("Fixed in", action.ReplyText);
    }

    [Fact]
    public async Task Commit_push_downgrades_when_source_ref_is_missing_and_does_not_commit()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Fetch = ctx.Fetch with {PullRequest = ctx.Fetch.PullRequest! with {SourceRefName = null}};
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve!.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> {[1] = ResolutionOutcome.Fixed};

        await new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(git.Commits);
        Assert.Empty(ctx.Resolve!.AppliedResolutions);
        Assert.Equal(ResolutionOutcome.OutOfScope, ctx.Resolve!.ResolutionOutcomes[1]);
    }

    [Fact]
    public async Task Commit_push_rejects_claim_loss_and_remote_pin_mismatch_before_push()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.PublishGuard = () => false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(git.Commits);

        ctx.PublishGuard = null;
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };
        git.RemoteTip = "moved";
        await Assert.ThrowsAsync<PrHeadChangedException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(git.Pushes);
        var audit = Assert.Single(store.ResolveActions);
        Assert.Equal(ResolutionOutcome.PushFailed, audit.Outcome);
        Assert.NotNull(audit.CommitSha);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Definitive_rejection_response_loss_recovers_without_orphaned_intent(bool sameRun, bool cas)
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { LocalHeadSha = "head-sha", RemoteTip = cas ? "head-sha" : "moved",
            ThrowOnPush = cas ? new PrHeadChangedException("head-sha", "moved") : null };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1), Comment(2)];
        ctx.Resolve.ThreadVerdicts = [new(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome>
            { [1] = ResolutionOutcome.Fixed, [2] = ResolutionOutcome.Deferred };
        store.AfterResolveActionsSave = () =>
        {
            if (store.ResolveActions.Any(a => a.Outcome == ResolutionOutcome.PushFailed))
                throw new IOException("durable rejection response lost");
        };
        await Assert.ThrowsAsync<PrHeadChangedException>(() => new ResolveCommitPushStage(git, store,
            ResolveCommitGranularity.Single, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(store.PushedFixes);
        var actions = store.ResolveActions.ToArray();
        Assert.Equal(ResolutionOutcome.PushFailed, actions[0].Outcome);
        Assert.Equal(ResolutionOutcome.Deferred, actions[1].Outcome);
        store.AfterResolveActionsSave = null;
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            Threads = [new(1, null, ReviewThreadStatus.Active, []), new(2, null, ReviewThreadStatus.Active, [])] };
        using var recovery = Context(sameRun ? ctx.RunId : Guid.NewGuid());
        await new RecoverResolveStage(source, store, git, false).ExecuteAsync(recovery, CancellationToken.None);
        Assert.True(recovery.Terminated);
        Assert.All(store.ResolveActions, action => Assert.True(action.ReplyPosted));
        Assert.Equal(actions.Select(a => a.ReplyText), source.Replies.Select(r => r.Text));
        Assert.Empty(store.PushedFixes);
        Assert.Single(git.Commits);
        Assert.Empty(git.Pushes);
        Assert.Empty(store.Runs);
        Assert.False(await store.IsExecutionFinalizedAsync(recovery.RunId, CancellationToken.None));
    }

    [Fact]
    public async Task Commit_push_rejects_claim_loss_at_the_push_boundary()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        var held = true;
        ctx.PublishGuard = () => held;
        git.BeforeRemoteTip = () => held = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));

        Assert.Single(git.Commits);
        Assert.Empty(git.Pushes);
        var audit = Assert.Single(store.ResolveActions);
        Assert.NotEqual(ResolutionOutcome.PushFailed, audit.Outcome);
        Assert.False(Assert.Single(store.PushedFixes).Pushed);
    }

    [Fact]
    public async Task Commit_failure_persists_unpublished_outcome_before_failing()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps {ThrowOnCommit = new InvalidOperationException("commit failed"), LocalHeadSha = "head-sha" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve!.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> {[1] = ResolutionOutcome.Fixed};

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        var audit = Assert.Single(store.ResolveActions);
        Assert.Equal(ResolutionOutcome.PushFailed, audit.Outcome);
        Assert.Null(audit.CommitSha);
        Assert.Empty(git.Pushes);
    }

    [Fact]
    public async Task Reply_deduplicates_existing_bot_reply_and_honors_status_opt_in()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var body = CommentFormatter.WithBotPreamble("Fixed in abcdef1 — fix: update. applied");
        var action = new ResolveAction(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "abcdef123", false, DateTimeOffset.UtcNow, body);
        await store.SaveResolveActionsAsync(Key, run, [action], CancellationToken.None);
        var ctx = Context(run);
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(1, "k1", ReviewThreadStatus.Active,
                [
                    new ThreadComment("bot", "bot", true, body, DateTimeOffset.UtcNow),
                    new ThreadComment("bot", "bot", ThreadCommentOrigin.System, "thread status updated", DateTimeOffset.UtcNow.AddMinutes(1)),
                ])
            ]
        };

        await new ReplyCommentsStage(source, store, setFixedStatus: true).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(source.Replies);
        Assert.Contains((1, ReviewThreadStatus.Fixed), source.StatusChanges);
        Assert.True(store.ResolveActions[0].ReplyPosted);
    }

    [Fact]
    public async Task Reply_never_marks_a_human_authored_thread_fixed()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var body = CommentFormatter.WithBotPreamble("Fixed in abcdef1 — fix: update. applied");
        var action = new ResolveAction(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
            "abcdef123", false, DateTimeOffset.UtcNow, body);
        await store.SaveResolveActionsAsync(Key, run, [action], CancellationToken.None);
        var ctx = Context(run);
        // Human-authored thread (no bot dedupe key): a Fixed outcome must not close it.
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(1, null, ReviewThreadStatus.Active,
                    [new ThreadComment("bot", "bot", true, body, DateTimeOffset.UtcNow)])
            ]
        };

        await new ReplyCommentsStage(source, store, setFixedStatus: true).ExecuteAsync(ctx, CancellationToken.None);

        Assert.DoesNotContain(source.StatusChanges, change => change.Item1 == 1);
        Assert.True(store.ResolveActions[0].ReplyPosted);
    }

    [Fact]
    public async Task Reply_persists_exact_body_before_posting()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        await store.SaveResolveActionsAsync(Key, run,
        [
            new ResolveAction(0, run, 4, TriageVerdict.Question, ResolutionOutcome.Question,
                null, false, DateTimeOffset.UtcNow)
        ], CancellationToken.None);
        var ctx = Context(run);
        ctx.Resolve!.ThreadVerdicts =
        [
            new ThreadVerdict(4, TriageVerdict.Question, "please explain", "high",
                Answer: "The API is async.")
        ];

        await new ReplyCommentsStage(source, store, setFixedStatus: false).ExecuteAsync(ctx, CancellationToken.None);

        var posted = Assert.Single(source.Replies);
        Assert.Equal(posted.Text, Assert.Single(store.ResolveActions).ReplyText);
        Assert.True(posted.Text.Contains("The API is async.", StringComparison.Ordinal));
        Assert.Contains(source.StatusChanges, status => status.ThreadId == 1000 && status.Status == ReviewThreadStatus.Closed);
    }

    [Fact]
    public async Task Reply_formats_resolution_outcomes_and_leaves_deferred_summary_active()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        var outcomes = new[]
        {
            ResolutionOutcome.AgentDeclined,
            ResolutionOutcome.NonIssue,
            ResolutionOutcome.Question,
            ResolutionOutcome.AlreadyFixed,
            ResolutionOutcome.PushFailed,
            ResolutionOutcome.OutOfScope,
            ResolutionOutcome.Deferred,
        };
        await store.SaveResolveActionsAsync(Key, run, outcomes.Select((outcome, index) => new ResolveAction(
            0, run, index + 1, TriageVerdict.Actionable, outcome, null, false, DateTimeOffset.UtcNow)).ToArray(),
            CancellationToken.None);
        var ctx = Context(run);
        ctx.Resolve!.ThreadVerdicts = outcomes.Select((outcome, index) => new ThreadVerdict(
            index + 1, TriageVerdict.Question, "Not a defect", "high", Answer: "Use the async API.")).ToArray();

        await new ReplyCommentsStage(source, store, setFixedStatus: false).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(outcomes.Length, source.Replies.Count);
        Assert.Contains(source.Replies, reply => reply.Text.Contains("No change made.", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("Not a defect", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("Use the async API.", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("already holds on head-sh", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("could not be published", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("needs a human decision", StringComparison.Ordinal));
        Assert.Contains(source.Replies, reply => reply.Text.Contains("re-queued for the next resolve run", StringComparison.Ordinal));
        Assert.Contains("- Deferred: #7", Assert.Single(source.GeneralComments));
        Assert.Empty(source.StatusChanges);
    }


    [Fact]
    public async Task Triage_agent_registers_only_read_context_verdict_and_completion_capabilities()
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("RecordVerdict", new Dictionary<string, object?>
            {
                ["threadId"] = 1, ["verdict"] = "OutOfScope", ["evidence"] = "unclear", ["confidence"] = "low",
            })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["summary"] = "done"})));

        await new NativeReviewAgent(new FakeChatClientFactory(chat)).RunTriageAsync(
            "triage", new ReviewCollector(), new ContextStore(), _Root,
            new HashSet<string>(), null, null, new HashSet<long> {1}, CancellationToken.None);

        var tools = chat.ReceivedOptions.First()?.Tools?.Select(tool => tool.Name).ToArray() ?? [];
        Assert.Contains("RecordVerdict", tools);
        Assert.Contains("TaskDone", tools);
        Assert.Contains("ReadContext", tools);
        Assert.DoesNotContain("EditFile", tools);
        Assert.DoesNotContain("RecordFinding", tools);
        Assert.DoesNotContain("RecordUncertainty", tools);
    }

    [Fact]
    public async Task Triage_stage_fails_closed_when_the_agent_attempts_a_write_tool()
    {
        var file = Path.Combine(_Root, "A.cs");
        File.WriteAllText(file, "original\n");
        // The model attempts an edit through the triage pass: no write tool is registered,
        // so the attempt must never reach the filesystem — fail closed, pass continues.
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
            {
                ["path"] = "A.cs",
                ["edits"] = new List<object> {new Dictionary<string, object?> {["replacement"] = "pwned"}},
            })),
            ScriptedChatClient.FunctionCalls(("RecordVerdict", new Dictionary<string, object?>
            {
                ["threadId"] = 1, ["verdict"] = "OutOfScope", ["evidence"] = "unclear", ["confidence"] = "low",
            })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["summary"] = "done"})));
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];

        await new TriageCommentsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal("original\n", File.ReadAllText(file));
        Assert.Single(ctx.Resolve!.ThreadVerdicts);
    }

    private sealed class ProcessRunner(bool success) : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(IReadOnlyList<string> argv, string? workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
            => Task.FromResult(new ProcessRunResult(success ? 0 : 1, "", success ? "" : "failed", false));
    }
}

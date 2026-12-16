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
        var writer = new FakeAgentTraceWriter();
        var agent = new NativeReviewAgent(new FakeChatClientFactory(script), traceWriter: writer);
        var ctx = Context();
        ctx.RunKind = RunKind.Resolve;
        ctx.Resolve!.ResolvableComments = [Comment(1, true, new ThreadAnchor("src/A.cs", 1, 1)), Comment(2, true, new ThreadAnchor("src/B.cs", 1, 1))];
        await new TriageCommentsStage(agent, batchSize: 1).ExecuteAsync(ctx, CancellationToken.None);
        ctx.Resolve.ResolvePlan = new ResolvePlan([
            new PlannedFix(1, new ThreadAnchor("A.cs", 1, 1), "fix", "A.cs:1", ["A.cs"]),
            new PlannedFix(2, new ThreadAnchor("B.cs", 1, 1), "fix", "B.cs:1", ["B.cs"])], new HashSet<string> { "A.cs", "B.cs" }, []);
        await new ApplyFixesStage(agent, 2).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(4, script.Calls);
        Assert.Equal(4, writer.Traces.Count);
        Assert.Equal(4, writer.Traces.Select(trace => trace.PassId).Distinct().Count());
        Assert.All(writer.Traces, trace =>
        {
            Assert.Equal(ctx.RunId, trace.RunId);
            Assert.Equal("Resolve", trace.RunKind);
        });
        Assert.Equal(["TriageComments", "TriageComments", "ApplyFixes", "ApplyFixes"], writer.Traces.Select(trace => trace.Stage));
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
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.PublishGuard = () => false;
        await Assert.ThrowsAsync<InvalidOperationException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(git.Commits);

        ctx.PublishGuard = null;
        git.RemoteTip = "moved";
        await Assert.ThrowsAsync<PrHeadChangedException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));
        Assert.Empty(git.Pushes);
        var audit = Assert.Single(store.ResolvePushIntents);
        Assert.Null(audit.ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Commit_push_persists_a_pinned_reply_intent_before_push_and_confirms_only_after_success()
    {
        var events = new List<string>();
        var store = new FakeFindingStore
        {
            BeforeSaveResolvePushIntent = _ => events.Add("intent"),
        };
        var git = new FakeGitOps
        {
            BeforePush = _ => { events.Add("push"); return Task.CompletedTask; },
        };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.ResolutionDetails = new Dictionary<int, string> { [1] = "updated the return value." };
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "updated the return value.", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(["intent", "push"], events);
        var intent = Assert.Single(store.ResolvePushIntents);
        Assert.Equal(ctx.RunId, intent.RunId);
        Assert.Equal("head-sha", intent.PinnedHeadSha);
        Assert.Equal("feature", intent.BranchName);
        Assert.Equal("fake-0000000000000000000000000000000000000001", Assert.Single(intent.CommitShas));
        var action = Assert.Single(intent.Actions);
        Assert.Equal(1, action.ThreadId);
        Assert.Equal(intent.CommitShas[0], action.CommitSha);
        Assert.Contains("updated the return value", action.ReplyText, StringComparison.Ordinal);
        Assert.NotNull(intent.ConfirmedAt);
        Assert.False(intent.SummaryPosted);
    }

    [Theory]
    [InlineData(ResolveCommitGranularity.PerThread, 2)]
    [InlineData(ResolveCommitGranularity.Single, 1)]
    public async Task Captured_summary_uses_the_committed_snapshot_for_every_commit_subject(
        ResolveCommitGranularity granularity, int expectedCommits)
    {
        var store = new FakeFindingStore();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1), Comment(2)];
        ctx.Resolve.ThreadVerdicts =
        [
            new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high"),
            new ThreadVerdict(2, TriageVerdict.Actionable, "B.cs:1", "high"),
        ];
        ctx.Resolve.AppliedResolutions =
        [
            new AppliedResolution(1, "fix first value", ["A.cs"]),
            new AppliedResolution(2, "fix second value", ["B.cs"]),
        ];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome>
        {
            [1] = ResolutionOutcome.Fixed, [2] = ResolutionOutcome.Fixed,
        };
        Assert.All(ctx.Resolve.AppliedResolutions, item => Assert.Null(item.CommitSha));

        await new ResolveCommitPushStage(new FakeGitOps(), store, granularity, "bot", "bot@example")
            .ExecuteAsync(ctx, CancellationToken.None);

        var intent = Assert.Single(store.ResolvePushIntents);
        Assert.Equal(expectedCommits, intent.CommitShas.Count);
        Assert.All(intent.Actions, action =>
        {
            Assert.False(string.IsNullOrWhiteSpace(action.CommitSubject));
            Assert.Contains($"- Commit: {action.CommitSha[..7]} — {action.CommitSubject}",
                intent.SummaryText, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Confirmed_push_replaces_deferred_retry_and_posts_only_the_captured_reply(bool completedRun)
    {
        var store = new FakeFindingStore();
        var previousRun = Guid.NewGuid();
        var humanAt = DateTimeOffset.UtcNow.AddMinutes(-2);
        await store.SaveResolveActionsAsync(Key, previousRun,
            [new ResolveAction(0, previousRun, 1, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, false, humanAt.AddMinutes(1), "Stale deferred reply")], CancellationToken.None);
        var source = new FakePullRequestSource
        {
            Threads = [new ReviewThread(1, null, ReviewThreadStatus.Active,
                [new ThreadComment("creator", "Creator", false, "/resolve fix this", humanAt)])],
        };
        var ctx = Context();
        ctx.Fetch = ctx.Fetch with { Threads = source.Threads };
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await new ResolveCommitPushStage(new FakeGitOps(), store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
            .ExecuteAsync(ctx, CancellationToken.None);
        await new ReplyCommentsStage(source, store, setFixedStatus: false).ExecuteAsync(ctx, CancellationToken.None);

        var intent = Assert.Single(store.ResolvePushIntents);
        Assert.Equal((1, Assert.Single(intent.Actions).ReplyText), Assert.Single(source.Replies));
        Assert.Equal(intent.SummaryText, Assert.Single(source.GeneralComments));
        Assert.Equal(ResolutionOutcome.Fixed, Assert.Single(store.ResolveActions).Outcome);
        Assert.True(store.ResolveActions[0].ReplyPosted);
        Assert.DoesNotContain(source.StatusChanges, change => change.Item1 == 1);
        if (completedRun)
            await store.SaveRunAsync(new ReviewRun(ctx.RunId, Key, "head-sha", ReviewKind.Full,
                ctx.StartedAt, DateTimeOffset.UtcNow, true, [], humanAt, "Resolve"), CancellationToken.None);
        var next = Context();
        next.RunKind = RunKind.Resolve;
        next.Trigger = EnqueueTrigger.Discovery;
        next.Fetch = next.Fetch with { Threads = source.Threads };
        await new ResolveGateStage(store, new HashSet<string>(["creator"]), requireCommand: true)
            .ExecuteAsync(next, CancellationToken.None);
        Assert.Equal(completedRun ? ResolveGateDecision.NoNewComments.ToString() : null, next.TerminationReason);
        await new CollectCommentsStage(source, store, new HashSet<string>(), requireCommand: true)
            .ExecuteAsync(next, CancellationToken.None);
        Assert.Empty(next.Resolve!.ResolvableComments);
    }

    [Fact]
    public async Task Commit_push_claim_loss_after_intent_persistence_prevents_push_and_keeps_unknown_intent()
    {
        var claimHeld = true;
        var store = new FakeFindingStore
        {
            BeforeSaveResolvePushIntent = _ => claimHeld = false,
        };
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };
        ctx.PublishGuard = () => claimHeld;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Empty(git.Pushes);
        Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Commit_push_head_movement_after_intent_persistence_prevents_push()
    {
        var git = new FakeGitOps();
        var store = new FakeFindingStore { BeforeSaveResolvePushIntent = _ => git.RemoteTip = "moved" };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await Assert.ThrowsAsync<PrHeadChangedException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Empty(git.Pushes);
        Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Oversized_reply_payload_fails_before_push_and_does_not_store_an_unbounded_intent()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.ResolutionDetails = new Dictionary<int, string> { [1] = new string('x', 65_000) };
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Empty(store.ResolvePushIntents);
        Assert.Empty(git.Pushes);
        Assert.Equal(ResolutionOutcome.PushFailed, Assert.Single(store.ResolveActions).Outcome);
    }

    [Fact]
    public async Task Commit_push_transport_failure_keeps_intent_unknown_without_retry_or_failure_reply()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps { ThrowOnPush = new IOException("connection reset after server accepted") };
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await Assert.ThrowsAsync<IOException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Single(git.PushAttempts);
        Assert.Empty(git.Pushes);
        Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Commit_push_confirmation_failure_retains_the_unknown_intent_after_one_successful_push()
    {
        var store = new FakeFindingStore { ThrowOnConfirmResolvePushIntent = new IOException("confirmation unavailable") };
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        ctx.Resolve.ResolutionOutcomes = new Dictionary<int, ResolutionOutcome> { [1] = ResolutionOutcome.Fixed };

        await Assert.ThrowsAsync<IOException>(() =>
            new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example")
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Single(git.PushAttempts);
        Assert.Single(git.Pushes);
        Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Commit_push_rejects_claim_loss_at_the_push_boundary()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps();
        var ctx = Context();
        ctx.Resolve!.ResolvableComments = [Comment(1)];
        ctx.Resolve!.ThreadVerdicts = [new ThreadVerdict(1, TriageVerdict.Actionable, "A.cs:1", "high")];
        ctx.Resolve!.AppliedResolutions = [new AppliedResolution(1, "fixed", ["A.cs"])];
        var calls = 0;
        ctx.PublishGuard = () => ++calls < 2; // holds "before resolve commit", lost "at resolve push"

        await Assert.ThrowsAsync<InvalidOperationException>(() => new ResolveCommitPushStage(git, store, ResolveCommitGranularity.PerThread, "bot", "bot@example").ExecuteAsync(ctx, CancellationToken.None));

        var commit = Assert.Single(git.Commits);
        Assert.Equal("bot", commit.AuthorName);
        Assert.Equal("bot@example", commit.AuthorEmail);
        Assert.Empty(git.Pushes);
        Assert.Null(Assert.Single(store.ResolvePushIntents).ConfirmedAt);
        Assert.Empty(store.ResolveActions);
    }

    [Fact]
    public async Task Commit_failure_persists_unpublished_outcome_before_failing()
    {
        var store = new FakeFindingStore();
        var git = new FakeGitOps {ThrowOnCommit = new InvalidOperationException("commit failed")};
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
    public async Task Reply_reconciles_confirmed_push_intent_from_captured_payload_once()
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        const string reply = "Captured fixed outcome.";
        await store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(run, "head-sha", "feature",
            ["commit-sha"],
            [new ResolvePushIntentAction(1, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                "commit-sha", "fix(resolve): update", reply)],
            "Captured summary.", true, DateTimeOffset.UtcNow, null, new HashSet<int>(), false), CancellationToken.None);
        await store.ConfirmResolvePushIntentAsync(Key, run, DateTimeOffset.UtcNow, CancellationToken.None);
        var ctx = Context(run);
        ctx.Fetch = ctx.Fetch with
        {
            Threads = [new ReviewThread(1, null, ReviewThreadStatus.Active,
                [new ThreadComment("human", "Human", false, "Please fix", DateTimeOffset.UtcNow)])],
        };

        var stage = new ReplyCommentsStage(source, store, setFixedStatus: true);
        await stage.ExecuteAsync(ctx, CancellationToken.None);
        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal((1, reply), Assert.Single(source.Replies));
        Assert.Equal("Captured summary.", Assert.Single(source.GeneralComments));
        Assert.DoesNotContain(source.StatusChanges, change => change.Item1 == 1);
        Assert.Contains(1, Assert.Single(store.ResolvePushIntents).RepliedThreadIds);
        Assert.True(Assert.Single(store.ResolvePushIntents).SummaryPosted);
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

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, false)]
    [InlineData(ReviewThreadStatus.ByDesign, false)]
    [InlineData(ReviewThreadStatus.WontFix, true)]
    [InlineData(ReviewThreadStatus.ByDesign, true)]
    public async Task Reconciled_fixed_outcomes_never_overwrite_a_later_human_decision(ReviewThreadStatus status, bool durableIntent)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        const string body = "Already captured fixed outcome.";
        if (durableIntent)
        {
            await store.SaveResolvePushIntentAsync(Key, new ResolvePushIntent(run, "head-sha", "feature",
                ["commit-sha"], [new ResolvePushIntentAction(1, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                    "commit-sha", "fix(resolve): update", body)], "Captured summary.", true,
                DateTimeOffset.UtcNow, null, new HashSet<int>(), false), CancellationToken.None);
            await store.ConfirmResolvePushIntentAsync(Key, run, DateTimeOffset.UtcNow, CancellationToken.None);
        }
        else
        {
            await store.SaveResolveActionsAsync(Key, run, [new ResolveAction(0, run, 1, TriageVerdict.Actionable,
                ResolutionOutcome.Fixed, "commit-sha", false, DateTimeOffset.UtcNow, body)], CancellationToken.None);
        }
        using var ctx = Context(run);
        ctx.Fetch = ctx.Fetch with { Threads = [new ReviewThread(1, "k1", status,
            [new ThreadComment("bot", "ReviewForge", true, body, DateTimeOffset.UtcNow)])] };

        await new ReplyCommentsStage(source, store, setFixedStatus: true).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(source.Replies);
        Assert.DoesNotContain(source.StatusChanges, change => change.ThreadId == 1);
        if (durableIntent) Assert.Contains(1, Assert.Single(store.ResolvePushIntents).RepliedThreadIds);
        else Assert.True(Assert.Single(store.ResolveActions).ReplyPosted);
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

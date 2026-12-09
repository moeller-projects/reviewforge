using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class NoFixSourceRuntimeTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "no-fix-source-" + Guid.NewGuid().ToString("N"));
    public NoFixSourceRuntimeTests() => Directory.CreateDirectory(Path.Combine(_Root, "findings"));
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, false, true, true)]
    public async Task Configured_no_fix_review_bootstraps_before_host_and_only_auto_approves_analyzer(bool sqlite, bool analyzer, bool forged, bool autoFix)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "runtime.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var content = analyzer ? "var stаte = 1;\n" : "Dereference();\n";
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + content,
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), content) };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = forged ? "security" : "csharp" })),
            ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?> {
                ["ruleId"] = forged ? "homoglyph/mixed-script-identifier" : "csharp.null-deref", ["title"] = "Model claim", ["severity"] = "high",
                ["category"] = "bug", ["description"] = "Original model claim", ["snippet"] = content.Trim(),
                ["filePath"] = "a.cs", ["startLine"] = 1 }),
                ("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = autoFix, AllowAllRules = true, AllowedAuthors = [source.Pr.CreatorId] },
            findingFixers: [new StubFixer(forged ? "homoglyph/mixed-script-identifier" : "csharp.null-deref",
                new Dictionary<string, string> { ["Dereference();"] = "Guarded();" })]);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        var writes = 0;
        source.BeforeHostWrite = () =>
        {
            writes++;
            var envelope = store.GetSourcePublicationAsync(request.RunId, ct).GetAwaiter().GetResult();
            Assert.NotNull(envelope); Assert.True(envelope.PlanFrozen);
            Assert.Contains("Original narrative", envelope.Snapshot.Narrative.ReviewSummary);
            Assert.False(envelope.Snapshot.Run.Success);
        };
        using var ctx = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        var run = (await store.GetRunAsync(request.RunId, ct))!;
        var sourceState = await store.GetSourcePublicationAsync(request.RunId, ct);
        Assert.NotNull(sourceState); Assert.True(sourceState.IsComplete); Assert.True(run.Success);
        var model = Assert.Single(run.FindingObservations!, o => o.Origin == CandidateOrigin.Model);
        Assert.Equal(FindingVerificationStatus.Unverified, model.Verification);
        Assert.Equal("disabled", model.VerificationReason);
        var events = await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(run.Id, ct);
        Assert.DoesNotContain(events, d => d.FindingId == model.Id.ToString("N"));
        Assert.Equal(analyzer ? 1 : 0, events.Count);
        Assert.All(events, d => { Assert.Equal(DecisionOrigin.Policy, d.Origin); Assert.Equal("policy:auto", d.Actor); });
        Assert.Equal(analyzer ? 1 : 0, source.PostedFindings.Count);
        Assert.Null(await ((IFixContinuationStore)store).GetFixContinuationAsync(run.Id, ct));
        Assert.True(writes > 0);
        Assert.Equal(ReviewerVote.WaitingForAuthor, source.Votes.Last().Vote);
        Assert.Equal(2, chat.Calls);
        var claims = new InFlightClaims();
        var decisionService = new FindingDecisionService(store, (IFindingDecisionStore)store, TimeProvider.System, claims);
        var id = model.Id.ToString("N");
        Assert.Equal(FindingDecisionStatus.RunNotEditable, (await decisionService.DecideAsync(run.Id, id, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        await ((IRunExecutionStore)store).FinalizeExecutionAsync(run.Id, DateTimeOffset.UtcNow, ct);
        Assert.Equal(FindingDecisionStatus.Saved, (await decisionService.DecideAsync(run.Id, id, run.HeadSha,
            FindingDecisionState.Approved, null, "header-key", 0, ct)).Status);
        var runs = new RunSubmissionService(new InMemoryReviewQueue(), new RunTracker(), claims, store, TimeProvider.System,
            NullLogger<RunSubmissionService>.Instance);
        var api = new DraftReviewService(store, source, claims, runs, (IFindingDecisionStore)store,
            Options.Create(new ReviewOptions()), new FakeChatClientFactory(chat));
        var summaryCount = source.GeneralComments.Count; var votes = source.Votes.Count; var statuses = source.StatusChanges.Count;
        var manual = await api.PublishSelectedAsync(run.Id, new(run.HeadSha, [new(id, 1)]), ct);
        Assert.True(manual.Accepted, manual.ErrorCode); Assert.Equal(1, manual.PostedCount);
        Assert.Equal(summaryCount, source.GeneralComments.Count); Assert.Equal(votes, source.Votes.Count); Assert.Equal(statuses, source.StatusChanges.Count);
        Assert.Null(await ((IFixContinuationStore)store).GetFixContinuationAsync(run.Id, ct));
        Assert.True((await store.GetSourcePublicationAsync(run.Id, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(false, "confirmed")]
    [InlineData(true, "confirmed")]
    [InlineData(false, "rejected")]
    [InlineData(true, "rejected")]
    [InlineData(false, "failed")]
    [InlineData(true, "failed")]
    public async Task Configured_model_verdicts_gate_real_initial_policy_but_all_normal_runs_finish(bool sqlite, string verdict)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "verdict.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+Dereference();\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "Dereference();\n") };
        var key = ReviewForge.Core.Analysis.DedupeKey.Compute("csharp.null-deref", "a.cs", "Dereference();");
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "csharp" })),
            ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?> {
                ["ruleId"] = "csharp.null-deref", ["title"] = "Model claim", ["severity"] = "high", ["category"] = "bug",
                ["description"] = "Original claim", ["snippet"] = "Dereference();", ["filePath"] = "a.cs", ["startLine"] = 1 }),
                ("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })),
            ScriptedChatClient.Text(verdict == "failed" ? "malformed" : $"[{{\"key\":\"{key}\",\"verdict\":\"{verdict}\",\"reason\":\"server verifier result\"}}]"));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            verification: new() { Enabled = true });
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        using var ctx = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        Assert.True((await store.GetSourcePublicationAsync(request.RunId, ct))!.IsComplete);
        var data = (await store.GetRunAsync(request.RunId, ct))!;
        Assert.True(data.Success);
        Assert.Equal(verdict == "confirmed" ? FindingVerificationStatus.Confirmed : verdict == "rejected"
            ? FindingVerificationStatus.Rejected : FindingVerificationStatus.Failed, Assert.Single(data.FindingObservations!).Verification);
        Assert.Equal(verdict == "confirmed" ? 1 : 0, (await ((IFindingDecisionStore)store).GetFindingDecisionsAsync(request.RunId, ct)).Count);
        Assert.Equal(verdict == "confirmed" ? 1 : 0, source.PostedFindings.Count);
        Assert.Equal(verdict == "rejected" ? ReviewerVote.NoResponse : ReviewerVote.WaitingForAuthor, source.Votes.Last().Vote);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task Worker_recovers_exact_old_source_before_marker_without_models_or_configured_fixes(bool sqlite, bool summary, bool headMoved)
    {
        var ct = TestContext.Current.CancellationToken; var clock = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "restart.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit)], RetainPublicationEvidence = false };
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+var stаte = 1;\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "var stаte = 1;\n") };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })));
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), clock.GetUtcNow(),
            HeadSha: "head-sha", Trigger: EnqueueTrigger.Discovery, ForceReview: true, FixThreadId: 7);
        var queue = new SqliteReviewQueue(connection, clock: clock);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root);
        source.AfterPost = () =>
        {
            var state = store.GetSourcePublicationAsync(request.RunId, ct).GetAwaiter().GetResult()!;
            if (state.Progress.SummaryAttempted == summary) throw new IOException("accepted/disconnected");
        };
        using (var ctx = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
        {
            var failure = await Record.ExceptionAsync(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
            if (summary) Assert.IsType<IOException>(failure); else Assert.IsType<InvalidOperationException>(failure);
        }
        source.AfterPost = null;
        var original = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        var originalIds = original.Snapshot.Run.FindingObservations!.Select(o => o.Id).ToArray();
        // A stale marker cannot bypass an envelope, even when the source row separately looks successful.
        await ((IRunExecutionStore)store).FinalizeExecutionAsync(request.RunId, clock.GetUtcNow(), ct);
        await store.CompleteRunAsync(request.RunId, request.Pr, "head-sha", original.Snapshot.Run.StartedAt, clock.GetUtcNow(), ct);
        var pendingDecision = new FindingDecisionService(store, (IFindingDecisionStore)store, clock, new InFlightClaims());
        Assert.Equal(FindingDecisionStatus.RunNotEditable, (await pendingDecision.DecideAsync(request.RunId,
            originalIds[0].ToString("N"), "head-sha", FindingDecisionState.Approved, null, "header-key", 1, ct)).Status);
        if (headMoved) source.Pr = source.Pr with { SourceCommitSha = "new-head" };
        chat.ThrowOnResponse = new InvalidOperationException("no model on restart"); chat.ThrowOnResponseAfterCalls = 0;
        git.AfterCheckout = _ => throw new InvalidOperationException("no checkout on source restart");
        async Task RunWorker()
        {
            if (sqlite) store = new SqliteFindingStore(connection);
            clock.Advance(TimeSpan.FromMinutes(11));
            builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
                autoFix: new AutoFixOptions { Enabled = true, AllowAllRules = true, AllowedAuthors = [source.Pr.CreatorId] });
            var tracker = new RunTracker(); var claims = new InFlightClaims();
            using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
                builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
            await worker.StartAsync(ct);
            try
            {
                for (var i = 0; i < 500 && tracker.Get(request.RunId)?.State is not (RunState.Completed or RunState.Failed); i++) await Task.Delay(10, ct);
                for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
                Assert.NotNull(tracker.Get(request.RunId));
            }
            finally { await worker.StopAsync(ct); }
            Assert.Equal(0, claims.ActiveCount);
        }
        await RunWorker();
        Assert.Single(await queue.GetPendingAsync([request.Pr], ct));
        Assert.False((await store.GetSourcePublicationAsync(request.RunId, ct))!.IsComplete);
        var newer = request with { RunId = Guid.NewGuid(), HeadSha = "newer-request-head", FixThreadId = 99 };
        Assert.True(queue.TryEnqueue(newer).Accepted);
        await ((IRunExecutionStore)store).FinalizeExecutionAsync(newer.RunId, clock.GetUtcNow(), ct);
        var newerTracker = new RunTracker(); var newerClaims = new InFlightClaims();
        using (var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), newerTracker,
            builder, newerClaims, store, NullLogger<ReviewWorker>.Instance, clock))
        {
            await worker.StartAsync(ct);
            try
            {
                for (var i = 0; i < 300 && newerTracker.Get(newer.RunId)?.State != RunState.Skipped; i++) await Task.Delay(10, ct);
                Assert.Equal(RunState.Skipped, newerTracker.Get(newer.RunId)?.State);
            }
            finally { await worker.StopAsync(ct); }
        }
        Assert.Equal(request.RunId, Assert.Single(await queue.GetPendingAsync([request.Pr], ct)).Request.RunId);
        // Supply the original literal operation, not a new request's head or candidate identities.
        var binding = Assert.Single(original.FindingBindings);
        var findingId = source.PostedFindings.Single().ThreadId;
        source.Threads.Add(new(findingId, binding.Intent.DedupeKey, ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, binding.Intent.Target.NewBody, request.EnqueuedAt)], binding.Intent.Target.NewAnchor));
        if (summary)
        {
            source.Threads.Add(new(500, null, ReviewThreadStatus.Active,
                [new(source.User.Id, "bot", true, original.Progress.SummaryBody!, request.EnqueuedAt)]));
        }
        source.RetainPublicationEvidence = true;
        await RunWorker();
        Assert.Empty(await queue.GetPendingAsync([request.Pr], ct));
        var completed = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        Assert.True(completed.IsComplete); Assert.Equal(originalIds, completed.Snapshot.Run.FindingObservations!.Select(o => o.Id));
        Assert.Equal(request.EnqueuedAt, completed.Snapshot.Run.StartedAt);
        Assert.Equal(request.Trigger.ToString(), completed.Snapshot.Request!.Trigger);
        Assert.Equal(request.FixThreadId, completed.Snapshot.Request.FixThreadId);
        Assert.False(completed.Snapshot.Request.AutomaticFixesEnabled);
        Assert.Null(await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct));
        Assert.Equal(1, chat.Calls); Assert.Single(source.PostedFindings); Assert.Empty(git.Commits);
        Assert.Equal(headMoved, completed.Progress.SourceSuperseded);
    }

    [Theory]
    [InlineData("data")]
    [InlineData("policy")]
    [InlineData("plan")]
    public async Task Configured_policy_disconnect_restart_uses_original_data_without_any_model_replay(string window)
    {
        var ct = TestContext.Current.CancellationToken; var clock = new FakeTimeProvider(); var store = new FakeFindingStore();
        var connection = $"Data Source={Path.Combine(_Root, "policy.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, "old", ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "old report", clock.GetUtcNow().AddDays(-1))])];
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+var stаte = 1;\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "var stаte = 1;\n") };
        var key = ReviewForge.Core.Analysis.DedupeKey.Compute("homoglyph/mixed-script-identifier", "a.cs", "var stаte = 1;");
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })),
            ScriptedChatClient.Text($"{{\"key\":\"{key}\",\"status\":\"NoMatch\",\"threadIds\":[],\"reason\":\"different issue\"}}"));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), clock.GetUtcNow(), Trigger: EnqueueTrigger.Discovery);
        var queue = new SqliteReviewQueue(connection, clock: clock); queue.TryEnqueue(request);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        if (window == "data") store.AfterSourceDataSaved = () => throw new IOException("DATA response lost");
        if (window == "policy") store.AfterFindingDecisionAppend = () => throw new IOException("policy response lost");
        if (window == "plan") store.AfterSourceAdvanced = () => throw new IOException("plan response lost");
        using (var ctx = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
        var original = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        Assert.Empty(source.PostedFindings); Assert.Empty(source.GeneralComments); Assert.Empty(source.Replies); Assert.Empty(source.Votes);
        store.AfterSourceDataSaved = null; store.AfterFindingDecisionAppend = null; store.AfterSourceAdvanced = null;
        chat.ThrowOnResponse = new InvalidOperationException("no model on source resume");
        git.AfterCheckout = _ => throw new InvalidOperationException("no editing checkout on source resume");
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new() { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId], AllowAllRules = true });
        clock.Advance(TimeSpan.FromMinutes(11));
        var claims = new InFlightClaims(); var tracker = new RunTracker();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 500 && (await queue.GetPendingAsync([request.Pr], ct)).Count != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([request.Pr], ct));
        }
        finally { await worker.StopAsync(ct); }
        var complete = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        Assert.True(complete.IsComplete); Assert.True(original.SameSnapshot(complete));
        Assert.Single(await store.GetFindingDecisionHistoryAsync(request.RunId, original.Snapshot.Run.FindingObservations![0].Id.ToString("N"), 100, ct));
        Assert.Single(source.PostedFindings); Assert.Single(source.GeneralComments); Assert.Single(source.Replies);
        Assert.Equal(2, chat.Calls); Assert.Empty(git.Commits); Assert.Equal(0, claims.ActiveCount);
        Assert.Null(await store.GetFixContinuationAsync(request.RunId, ct));
    }

    [Fact]
    public async Task Optional_diagnostics_after_fulfilled_no_fix_source_do_not_withhold_marker_or_ack()
    {
        var ct = TestContext.Current.CancellationToken; var store = new FakeFindingStore();
        var source = new FakePullRequestSource(); var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })));
        var builder = PipelineBuilderTestFactory.Create(source, store, new FakeGitOps(), new FakeChatClientFactory(chat), _Root);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        store.AfterSourceAdvanced = () =>
        {
            if (store.GetSourcePublicationAsync(request.RunId, ct).GetAwaiter().GetResult()!.IsComplete)
                store.ThrowOnDiagnosticsUpdate = new IOException("optional diagnostics unavailable");
        };
        var ack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new InMemoryReviewQueue { OnAcknowledge = _ => ack.TrySetResult() }; queue.TryEnqueue(request);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance);
        await worker.StartAsync(ct);
        try { await ack.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); }
        finally { await worker.StopAsync(ct); }
        Assert.True((await store.GetSourcePublicationAsync(request.RunId, ct))!.IsComplete);
        Assert.True((await store.GetRunAsync(request.RunId, ct))!.Success);
        Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
        Assert.Equal(RunState.Failed, tracker.Get(request.RunId)?.State);
        Assert.Single(source.GeneralComments); Assert.Equal(0, claims.ActiveCount);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Zero_finding_fulfilled_source_before_marker_acks_without_reacquiring_another_claim(bool sqlite, bool alreadyFinalized)
    {
        var ct = TestContext.Current.CancellationToken; var clock = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "marker.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Clean original source" })));
        var git = new FakeGitOps();
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root);
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), clock.GetUtcNow());
        var queue = new SqliteReviewQueue(connection, clock: clock); queue.TryEnqueue(request);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        using (var ctx = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        Assert.True((await store.GetSourcePublicationAsync(request.RunId, ct))!.IsComplete);
        Assert.False(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(request.RunId, ct));
        chat.ThrowOnResponse = new InvalidOperationException("no model on marker-only reclaim");
        if (alreadyFinalized) await ((IRunExecutionStore)store).FinalizeExecutionAsync(request.RunId, clock.GetUtcNow(), ct);
        var claims = new InFlightClaims(); var newer = Guid.NewGuid(); claims.TryClaim(request.Pr, newer, out _);
        var original = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        var newerRun = original.Snapshot.Run with { Id = newer, StartedAt = clock.GetUtcNow().AddSeconds(1) };
        await store.SaveRunAsync(newerRun, ct);
        await store.CreateSourcePublicationAsync(SourcePublicationEnvelope.Bootstrap(original.Snapshot with
        {
            Run = newerRun,
            Request = original.Snapshot.Request! with { EnqueuedAt = newerRun.StartedAt },
        }), ct);
        clock.Advance(TimeSpan.FromMinutes(11));
        var tracker = new RunTracker(); var posts = source.GeneralComments.Count; var votes = source.Votes.Count;
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, clock);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && (await queue.GetPendingAsync([request.Pr], ct)).Count != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([request.Pr], ct));
        }
        finally { await worker.StopAsync(ct); }
        Assert.True(claims.IsHeldBy(request.Pr, newer)); claims.Release(request.Pr, newer);
        Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(request.RunId, ct));
        Assert.Equal(posts, source.GeneralComments.Count); Assert.Equal(votes, source.Votes.Count);
        Assert.Equal(RunState.Completed, tracker.Get(request.RunId)?.State);
        Assert.False((await store.GetSourcePublicationAsync(newer, ct))!.IsComplete);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Status_read_through_of_claimed_source_waits_for_envelope_and_execution_marker(bool sqlite, bool sourceComplete)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "source-status.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource();
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), clock.GetUtcNow());
        var run = new ReviewRun(request.RunId, request.Pr, source.Pr.SourceCommitSha, ReviewKind.Full,
            request.EnqueuedAt, null, false, [], FindingObservations: []);
        await store.SaveRunAsync(run, ct);
        var envelope = await store.CreateSourcePublicationAsync(SourcePublicationEnvelope.Bootstrap(new(run, source.Pr,
            source.User, new(), [], [], [], [], new(RunKind.Review, "Manual", false, null,
                request.EnqueuedAt, run.HeadSha, [], []))), ct);
        envelope = await store.AdvanceSourcePublicationAsync(run.Id, envelope.Revision,
            envelope.Progress with { Allocations = [] }, ct);
        await store.CompleteRunAsync(run.Id, run.Pr, run.HeadSha, run.StartedAt, clock.GetUtcNow(), ct);
        if (sourceComplete)
            await store.AdvanceSourcePublicationAsync(run.Id, envelope.Revision, envelope.Progress with
            {
                SummaryBody = "delivered summary", SummaryAttempted = true, SummaryThreadId = 7,
                SourceReviewPersisted = true, SourceCompleted = true,
            }, ct);
        var queue = new SqliteReviewQueue(connection, clock: clock);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        Assert.Null(queue.TryGetQueued(run.Id));
        var service = new RunSubmissionService(queue, new RunTracker(), new InFlightClaims(), store, clock,
            NullLogger<RunSubmissionService>.Instance);

        var status = await service.GetStatusAsync(run.Id, ct);

        Assert.NotNull(status);
        Assert.Equal(RunState.Running, status.State);
        Assert.Equal(sourceComplete ? "execution finalization pending" : "source publication pending", status.Detail);
        Assert.Equal(run.HeadSha, status.HeadSha);
        Assert.Equal(run.StartedAt, status.StartedAt);
        if (sourceComplete)
        {
            await ((IRunExecutionStore)store).FinalizeExecutionAsync(run.Id, clock.GetUtcNow(), ct);
            Assert.Equal(RunState.Completed, (await service.GetStatusAsync(run.Id, ct))!.State);
        }
    }
}

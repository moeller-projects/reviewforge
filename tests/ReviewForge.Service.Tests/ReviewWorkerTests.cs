using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public partial class ReviewWorkerTests
{
    private static readonly PrKey Key = new("o", "p", "r", 1);

    private sealed class FailingLeaseQueue(IReviewQueue inner, FakeTimeProvider clock, TimeSpan leaseDuration, string failureMode) : IReviewQueue
    {
        public TaskCompletionSource RenewAttempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int AcknowledgeCalls;
        public bool ThrowOnAcknowledge { get; init; }
        public int Capacity => inner.Capacity;
        public int ApproximateDepth => inner.ApproximateDepth;
        public EnqueueResult TryEnqueue(ReviewRequest request) => inner.TryEnqueue(request);
        public QueueLease? RenewClaim(QueueLease lease)
        {
            RenewAttempted.TrySetResult();
            return failureMode switch
            {
                "exception" => throw new IOException("queue unavailable"),
                "expired" => lease with { ExpiresAt = clock.GetUtcNow() },
                "healthy" => lease with { ExpiresAt = clock.GetUtcNow() + leaseDuration },
                _ => null,
            };
        }
        public bool Acknowledge(QueueLease lease)
        {
            Interlocked.Increment(ref AcknowledgeCalls);
            if (ThrowOnAcknowledge) throw new IOException("ack failed");
            return failureMode == "healthy" && inner.Acknowledge(lease);
        }
        public async IAsyncEnumerable<ClaimedReviewRequest> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var delivery in inner.ReadAllAsync(ct))
                yield return delivery with { Lease = delivery.Lease with { ExpiresAt = clock.GetUtcNow() + leaseDuration } };
        }
        public ReviewRequest? TryGetQueued(Guid runId) => inner.TryGetQueued(runId);
        public QueueRunSnapshot? TryGetByRunId(Guid runId) => inner.TryGetByRunId(runId);
        public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct)
            => inner.GetPendingAsync(prs, ct);
        public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingHistoryAsync(int count, CancellationToken ct)
            => inner.GetPendingHistoryAsync(count, ct);
    }

    private sealed class GuardedPublishStage(TaskCompletionSource entered, TaskCompletionSource release) : IReviewStage
    {
        public string Name => "finding";
        public bool Published { get; private set; }
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
        {
            using var registration = ct.Register(() => CancellationObserved.TrySetResult());
            entered.TrySetResult();
            await release.Task; // Deliberately ignore cancellation to exercise the final publish guard.
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before finding write");
            Published = true;
        }
    }

    private sealed class CountingPublishStage(string name) : IReviewStage
    {
        public string Name => name;
        public bool Started { get; private set; }
        public Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before {Name} write");
            Started = true;
            return Task.CompletedTask;
        }
    }

    private sealed class TestPipelineBuilder(IReadOnlyList<IReviewStage> stages) : IPipelineBuilder
    {
        public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
            => new(stages, NullLogger<ReviewPipeline>.Instance);
    }

    private sealed class Harness : IDisposable
    {
        private readonly string _WorkDir;
        public FakeTimeProvider Clock { get; } = new();
        public InMemoryReviewQueue Queue { get; } = new();
        public RunTracker Tracker { get; } = new();
        public InFlightClaims Claims { get; }
        public FakePullRequestSource Source { get; } = new();
        public FakeFindingStore Store { get; }
        public ReviewWorker Worker { get; }

        public Harness(
            FakePullRequestSource? source = null,
            FakeGitOps? git = null,
            FakeFindingStore? store = null,
            string cleanVote = "Approved",
            int workerCount = 1,
            ResolveOptions? resolveOptions = null,
            ScriptedChatClient? chat = null)
        {
            _WorkDir = Path.Combine(Path.GetTempPath(), "reviewforge-worker-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(_WorkDir, "findings"));
            Claims = new InFlightClaims();
            Store = store ?? new FakeFindingStore();
            Source = source ?? new FakePullRequestSource();
            var chatClientFactory = new FakeChatClientFactory(chat ?? new ScriptedChatClient(
                ScriptedChatClient.FunctionCalls(
                    ("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"}))));
            var builder = PipelineBuilderTestFactory.Create(
                Source,
                Store,
                git ?? new FakeGitOps(),
                chatClientFactory,
                _WorkDir,
                new ReviewOptions {CleanRunVote = cleanVote},
                resolveOptions);
            Worker = new ReviewWorker(
                Queue,
                Options.Create(new HostOptions {WorkerCount = workerCount}),
                Tracker,
                builder,
                Claims,
                Store,
                NullLogger<ReviewWorker>.Instance,
                Clock);
        }


        public void Dispose()
        {
            if (Directory.Exists(_WorkDir))
            {
                try
                {
                    Directory.Delete(_WorkDir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task Successful_run_writes_independent_execution_marker()
    {
        using var h = new Harness(
            source: new FakePullRequestSource { ChangedFiles = [new("A.cs", ChangedFileType.Edit)] },
            git: new FakeGitOps { Diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-class A {}\n+class A { int Value; }\n" });
        var id = Guid.NewGuid();
        h.Queue.TryEnqueue(new ReviewRequest(id, Key, h.Clock.GetUtcNow()));
        await h.Worker.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && h.Tracker.Get(id)?.State is not (RunState.Completed or RunState.Failed); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await h.Worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Completed, h.Tracker.Get(id)!.State);
        Assert.True(await h.Store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Trivial_success_makes_no_model_call_without_inventing_an_agent_session()
    {
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("must not invoke agent") };
        using var h = new Harness(
            source: new FakePullRequestSource { ChangedFiles = [new("A.cs", ChangedFileType.Edit)] },
            git: new FakeGitOps { Diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1,2 +1 @@\n class A {}\n-// removed\n" },
            chat: chat);
        var id = Guid.NewGuid();
        h.Queue.TryEnqueue(new ReviewRequest(id, Key, h.Clock.GetUtcNow()));
        await h.Worker.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && h.Tracker.Get(id)?.State is not (RunState.Completed or RunState.Failed); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await h.Worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Completed, h.Tracker.Get(id)!.State);
        Assert.Equal(0, chat.Calls);
        Assert.True(await h.Store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Provider_failure_and_provider_cancellation_are_both_recorded_as_failures(bool providerCancelled)
    {
        // Neither exception is the worker's stopping token, so both must be recorded as failures
        // rather than mistaken for host-shutdown cancellation.
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "A.cs" })))
        {
            ThrowOnResponse = providerCancelled ? new OperationCanceledException() : new InvalidOperationException("fixture failure"),
            ThrowOnResponseAfterCalls = 1,
        };
        using var h = new Harness(
            source: new FakePullRequestSource { ChangedFiles = [new("A.cs", ChangedFileType.Edit)] },
            git: new FakeGitOps { Diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-old\n+new\n" },
            chat: chat);
        var id = Guid.NewGuid();
        h.Queue.TryEnqueue(new ReviewRequest(id, Key, h.Clock.GetUtcNow()));
        await h.Worker.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && h.Tracker.Get(id)?.State != RunState.Failed; i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await h.Worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Failed, h.Tracker.Get(id)!.State);
        Assert.False(Assert.Single(h.Store.Runs, r => r.Id == id).Success);
    }

    [Fact]
    public async Task Configured_worker_count_processes_queue_requests_concurrently()
    {
        using var barrier = new Barrier(3);
        var source = new FakePullRequestSource {WorkItemBarrier = barrier};
        using var h = new Harness(source: source, workerCount: 3);
        for (var i = 0; i < 3; i++)
        {
            var request = new ReviewRequest(Guid.NewGuid(), Key with {PrId = i + 1}, h.Clock.GetUtcNow());
            Assert.True(h.Queue.TryEnqueue(request).Accepted);
        }

        using var cts = new CancellationTokenSource();
        await h.Worker.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 200 && barrier.CurrentPhaseNumber == 0; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            Assert.Equal(1, barrier.CurrentPhaseNumber);
            Assert.Equal(3, source.WorkItemFetches);
        }
        finally
        {
            cts.Cancel();
            await h.Worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task New_execution_does_not_write_legacy_profiles()
    {
        using var h = new Harness(store: new FakeFindingStore
            { ThrowOnModelProfileWrite = true, ThrowOnModelProfileFinalize = true },
            source: new FakePullRequestSource { ChangedFiles = [new("A.cs", ChangedFileType.Edit)] },
            git: new FakeGitOps { Diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-class A {}\n+class A { int Value; }\n" });
        var id = Guid.NewGuid();
        h.Queue.TryEnqueue(new ReviewRequest(id, Key, h.Clock.GetUtcNow()));
        await h.Worker.StartAsync(TestContext.Current.CancellationToken);
        for (var i = 0; i < 200 && h.Tracker.Get(id)?.State is not (RunState.Completed or RunState.Failed); i++)
            await Task.Delay(10, TestContext.Current.CancellationToken);
        await h.Worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Completed, h.Tracker.Get(id)!.State);
        Assert.True(await h.Store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
        Assert.Equal("legacy-unavailable", (await h.Store.ReadModelProfileAsync(id, 0, 10,
            h.Clock.GetUtcNow(), TestContext.Current.CancellationToken)).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Journal_storage_failure_is_visible_and_does_not_replace_original_failure(bool fetchFails)
    {
        var source = new FakePullRequestSource { ThrowOnGetPullRequest = fetchFails ? new InvalidOperationException("primary private-error") : null };
        using var h = new Harness(source: source, store: new FakeFindingStore { ThrowOnDiagnosticsUpdate = new InvalidOperationException("journal failed") });
        var id = Guid.NewGuid();
        h.Queue.TryEnqueue(new ReviewRequest(id, Key, h.Clock.GetUtcNow()));
        await h.Worker.StartAsync(TestContext.Current.CancellationToken);
        // The shell row is saved before the injected journal failure; wait for failure persistence to finish.
        for (var i = 0; i < 500; i++)
        {
            if (await h.Store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken)) break;
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
        await h.Worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(RunState.Failed, h.Tracker.Get(id)!.State);
        var run = Assert.Single(h.Store.Runs);
        Assert.False(run.Success);
        var stage = run.Diagnostics!.Stages.Last();
        Assert.Equal(fetchFails ? "FetchPrContext" : "BeginRun", stage.Stage);
        Assert.Equal(fetchFails ? "stage-failed" : "journal-write-failed", stage.FailureCode);
        Assert.True(await h.Store.IsExecutionFinalizedAsync(id, TestContext.Current.CancellationToken));
        Assert.False(h.Claims.IsHeldBy(Key, id));
    }

    [Theory]
    [InlineData("lost")]
    [InlineData("exception")]
    [InlineData("expired")]
    public async Task Worker_blocks_external_writes_and_fails_when_queue_lease_is_lost(string failureMode)
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var leaseDuration = failureMode == "expired" ? TimeSpan.FromSeconds(1) : TimeSpan.FromSeconds(3);
        var queue = new FailingLeaseQueue(new InMemoryReviewQueue(), clock, leaseDuration, failureMode);
        var runId = Guid.NewGuid();
        var request = new ReviewRequest(runId, Key, clock.GetUtcNow());
        Assert.True(queue.TryEnqueue(request).Accepted);
        var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(Key, runId, out _));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finding = new GuardedPublishStage(entered, release);
        var laterWrites = new[] { "summary", "vote", "reply", "push" }.Select(name => new CountingPublishStage(name)).ToArray();
        IReviewStage[] stages = [finding, .. laterWrites];
        var store = new FakeFindingStore();
        var tracker = new RunTracker();
        var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            new TestPipelineBuilder(stages), claims, store, NullLogger<ReviewWorker>.Instance, clock);
        using var stop = new CancellationTokenSource();
        await worker.StartAsync(stop.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            clock.Advance(TimeSpan.FromSeconds(1));
            if (failureMode != "expired")
                await queue.RenewAttempted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await finding.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            release.TrySetResult();

            for (var i = 0; i < 200 && store.Runs.Count == 0; i++)
                await Task.Delay(10, TestContext.Current.CancellationToken);

            Assert.False(finding.Published);
            Assert.All(laterWrites, stage => Assert.False(stage.Started));
            Assert.Equal(RunState.Failed, tracker.Get(runId)?.State);
            Assert.False(Assert.Single(store.Runs).Success);
            Assert.True(await store.IsExecutionFinalizedAsync(runId, TestContext.Current.CancellationToken));
            Assert.Equal(0, queue.AcknowledgeCalls); // sticky loss must not acknowledge even if the row still looks live
        }
        finally
        {
            release.TrySetResult();
            await stop.CancelAsync();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_skips_queued_run_when_another_run_owns_the_pr_claim()
    {
        using var h = new Harness();
        var runA = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runA, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runA, Key, h.Clock.GetUtcNow())).Accepted);

        h.Claims.Release(Key, runA); // the enqueue reservation is released before dequeue
        var runB = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runB, out _));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runA)?.State != RunState.Skipped; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var status = h.Tracker.Get(runA);
        Assert.Equal(RunState.Skipped, status?.State);
        Assert.Equal("claim lost while queued", status?.Detail);
        Assert.Equal(0, h.Source.ThreadFetches); // pipeline never ran
        Assert.True(h.Claims.IsHeldBy(Key, runB)); // the winner's claim is untouched

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Worker_transfers_enqueue_reservation_to_attempt_owner()
    {
        using var h = new Harness();
        var runA = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runA, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runA, Key, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        // Terminal status precedes the worker's finally block that releases its claim.
        for (var i = 0; i < 200 && (h.Tracker.Get(runA)?.State != RunState.Completed || h.Claims.IsClaimed(Key)); i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.Equal(RunState.Completed, h.Tracker.Get(runA)?.State);
        Assert.True(h.Source.ThreadFetches > 0); // pipeline ran
        Assert.True(h.Claims.TryClaim(Key, Guid.NewGuid(), out _)); // claim was released on completion

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Worker_runs_normally_when_claim_still_held()
    {
        using var h = new Harness();
        var runA = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runA, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runA, Key, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runA)?.State != RunState.Completed; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.Equal(RunState.Completed, h.Tracker.Get(runA)?.State);

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Worker_persists_failed_run()
    {
        using var h = new Harness(git: new FakeGitOps
        {
            ThrowOnGetDiff = new InvalidOperationException("git exploded"),
        });
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runId, Key, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Failed; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var status = h.Tracker.Get(runId)!;
        Assert.Equal(RunState.Failed, status.State);
        Assert.Equal(nameof(StageId.PrepareRepository), status.CurrentStage);
        Assert.Equal(h.Source.Pr.SourceCommitSha, status.HeadSha);
        Assert.Equal(2 * 100 / status.LoadedStages.Count, status.ProgressPercent);
        Assert.NotNull(status.EnqueuedAt);
        Assert.NotNull(status.StartedAt);
        Assert.NotNull(status.CompletedAt);
        var failed = Assert.Single(h.Store.RecentRuns);
        Assert.False(failed.Success);
        Assert.Equal(runId, failed.Id);
        Assert.Equal(Key, failed.Pr);
        Assert.NotNull(failed.Diagnostics);
        Assert.Equal("failed", failed.Diagnostics.Stages.Last().Outcome);
        Assert.Equal("PrepareRepository", failed.Diagnostics.Stages.Last().Stage);
        Assert.DoesNotContain("git exploded", JsonSerializer.Serialize(failed.Diagnostics));

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Worker_preserves_enqueued_head_when_initial_fetch_fails()
    {
        using var h = new Harness(source: new FailingFetchSource());
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(
            new ReviewRequest(runId, Key, h.Clock.GetUtcNow(), HeadSha: "candidate-head")).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Failed; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var failed = Assert.Single(h.Store.RecentRuns);
        Assert.Equal("candidate-head", failed.HeadSha);
        var status = h.Tracker.Get(runId)!;
        Assert.Equal("candidate-head", status.HeadSha);
        Assert.Equal(nameof(StageId.FetchPrContext), status.CurrentStage);
        Assert.Equal(0, status.ProgressPercent);

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task Worker_failure_persist_never_throws_when_store_fails()
    {
        using var h = new Harness(
            git: new FakeGitOps {ThrowOnGetDiff = new InvalidOperationException("git exploded")},
            store: new FakeFindingStore {ThrowOnSave = new InvalidOperationException("store down")});
        var pr2 = Key with {PrId = 2};
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runA, out _));
        Assert.True(h.Claims.TryClaim(pr2, runB, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runA, Key, h.Clock.GetUtcNow())).Accepted);
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runB, pr2, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runB)?.State != RunState.Failed; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        // The throwing store did not kill the worker: both runs failed and were drained.
        Assert.Equal(RunState.Failed, h.Tracker.Get(runA)?.State);
        Assert.Equal(RunState.Failed, h.Tracker.Get(runB)?.State);

        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }
    }


    [Fact]
    public async Task Worker_reports_real_definition_and_successful_gate_skip_without_persistence()
    {
        var source = new FakePullRequestSource();
        source.Pr = source.Pr with {IsDraft = true};
        using var h = new Harness(source: source);
        var request = new ReviewRequest(Guid.NewGuid(), Key, h.Clock.GetUtcNow());
        Assert.True(h.Queue.TryEnqueue(request).Accepted);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await h.Worker.StartAsync(cts.Token);
        try
        {
            for (var i = 0; i < 200 && h.Tracker.Get(request.RunId)?.State != RunState.Skipped; i++)
                await Task.Delay(25, TestContext.Current.CancellationToken);
            var status = h.Tracker.Get(request.RunId)!;
            Assert.Equal(RunState.Skipped, status.State);
            Assert.Equal(nameof(StageId.ReviewGate), status.CurrentStage);
            Assert.Equal(source.Pr.SourceCommitSha, status.HeadSha);
            Assert.Equal(Pipelines.Review(new ReviewOptions(), new AutoFixOptions(), new VerifyFindingsOptions(), true)
                .Stages.Select(id => id.ToString()), status.LoadedStages);
            Assert.Equal(2 * 100 / status.LoadedStages.Count, status.ProgressPercent);
            Assert.Equal(request.EnqueuedAt, status.EnqueuedAt);
            Assert.Equal(EnqueueTrigger.Manual, status.Trigger);
            Assert.Empty(h.Store.RecentRuns);
        }
        finally
        {
            await cts.CancelAsync();
            await h.Worker.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Worker_runs_resolve_pipeline_through_shared_builder()
    {
        var source = new FakePullRequestSource();
        using var h = new Harness(
            source: source,
            resolveOptions: new ResolveOptions {Enabled = true, AllowedAuthors = ["creator-1"]});
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(
            runId,
            Key,
            h.Clock.GetUtcNow(),
            HeadSha: source.Pr.SourceCommitSha,
            Trigger: EnqueueTrigger.ResolveCommand,
            Kind: RunKind.Resolve)).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);
        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Skipped; i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);

        Assert.Equal(RunState.Skipped, h.Tracker.Get(runId)?.State);
        Assert.False(h.Claims.IsHeldBy(Key, runId));
        var status = h.Tracker.Get(runId)!;
        Assert.Equal(nameof(StageId.ResolveGate), status.CurrentStage);
        Assert.Equal(Pipelines.Resolve(new ResolveOptions {Enabled = true}).Stages.Select(id => id.ToString()), status.LoadedStages);
        Assert.Equal(EnqueueTrigger.ResolveCommand, status.Trigger);
        Assert.Empty(h.Store.RecentRuns);

        await cts.CancelAsync();
        try { await workerTask; } catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task Worker_persists_resolve_disabled_failure()
    {
        using var h = new Harness();
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(
            runId, Key, h.Clock.GetUtcNow(), Trigger: EnqueueTrigger.ResolveCommand, Kind: RunKind.Resolve)).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = h.Worker.StartAsync(cts.Token);
        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Failed; i++)
            await Task.Delay(25, TestContext.Current.CancellationToken);

        Assert.Equal(RunState.Failed, h.Tracker.Get(runId)?.State);
        var failure = Assert.Single(h.Store.RecentRuns);
        Assert.False(failure.Success);
        Assert.Equal("Resolve", failure.Pipeline);

        await cts.CancelAsync();
        try { await workerTask; } catch (OperationCanceledException) { }
    }

    private sealed class FailingFetchSource : FakePullRequestSource
    {
        public override Task<PullRequest> GetPullRequestAsync(PrKey pr, CancellationToken ct)
            => Task.FromException<PullRequest>(new InvalidOperationException("fetch failed"));
    }

    /// <summary>Source that hangs in the PR fetch until the run token is cancelled.</summary>
    private sealed class StallingSource : FakePullRequestSource
    {
        public override async Task<PullRequest> GetPullRequestAsync(PrKey pr, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable");
        }
    }

    [Fact]
    public async Task Worker_returns_cleanly_when_host_cancels_mid_run()
    {
        using var h = new Harness(source: new StallingSource());
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runId, Key, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource();
        _ = h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Running; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.Equal(RunState.Running, h.Tracker.Get(runId)?.State); // stalled inside the run
        // StopAsync cancels the worker token and waits for the run loop to unwind — the
        // worker must swallow the shutdown OCE rather than rethrowing it.
        await h.Worker.StopAsync(CancellationToken.None);

        Assert.False(h.Claims.IsHeldBy(Key, runId), "claim must be released even on shutdown mid-run");
        // Shutdown leaves a truthful record (P1-12): the mid-run cancellation is persisted
        // as a failure, not silently dropped — otherwise the run would linger as a shell.
        var record = Assert.Single(h.Store.Runs, r => r.Id == runId);
        Assert.False(record.Success);
        Assert.NotNull(record.CompletedAt);
        Assert.NotNull(record.Diagnostics);
        Assert.Equal("cancelled", record.Diagnostics.Stages.Last().Outcome);
        Assert.Equal("cancelled", record.Diagnostics.Stages.Last().FailureCode);
        Assert.True(await h.Store.IsExecutionFinalizedAsync(runId, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Pipeline_definition_accepts_clean_run_vote_none()
    {
        var definition = Pipelines.Review(
            new ReviewOptions {CleanRunVote = "None"},
            new AutoFixOptions(),
            new VerifyFindingsOptions(),
            hasGitOps: true);

        Assert.Null(definition.Features.CleanRunVote);
    }

    [Fact]
    public void Pipeline_builder_does_not_create_findings_directory()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-nofs-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = PipelineBuilderTestFactory.Create(
                new FakePullRequestSource(),
                new FakeFindingStore(),
                new FakeGitOps(),
                new FakeChatClientFactory(new ScriptedChatClient(
                    ScriptedChatClient.FunctionCalls(
                        ("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})))),
                root);
            var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
            using var context = new ReviewContext(Key, request.EnqueuedAt, request.RunId);

            builder.Build(RunKind.Review, request, context);
            builder.Build(RunKind.Review, request, context);

            // Runtime artifact directories belong to WorkspaceStartupTask, not pipeline assembly.
            Assert.False(Directory.Exists(Path.Combine(root, "findings")));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>Returns a changed PR head on the second fetch (force-push mid-run).</summary>
    private sealed class HeadChangingSource : FakePullRequestSource
    {
        private int _Fetches;

        public override Task<PullRequest> GetPullRequestAsync(PrKey pr, CancellationToken ct)
        {
            var pull = _Fetches++ == 0
                ? new PullRequest(1, "t", null, "head-a", "base", "url", false, "creator-1", "PR Author")
                : new PullRequest(1, "t", null, "head-b", "base", "url", false, "creator-1", "PR Author");
            return Task.FromResult(pull);
        }
    }

    // Single-use deterministic persistence gate for this lifecycle regression, not a throwing-store duplicate.
    private sealed class BlockingFailureStore : FakeFindingStore
    {
        public TaskCompletionSource FailureStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ContinueFailure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task SaveRunAsync(ReviewRun run, CancellationToken ct)
        {
            if (!run.Success && run.CompletedAt is not null)
            {
                FailureStarted.TrySetResult();
                await ContinueFailure.Task.WaitAsync(ct);
            }
            await base.SaveRunAsync(run, ct);
        }
    }

    [Fact]
    public async Task Failed_status_does_not_imply_cleanup_is_finished_but_stop_awaits_claim_release()
    {
        var store = new BlockingFailureStore();
        using var h = new Harness(source: new HeadChangingSource(), store: store);
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runId, Key, h.Clock.GetUtcNow())).Accepted);
        await h.Worker.StartAsync(CancellationToken.None);
        try
        {
            await store.FailureStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(RunState.Failed, h.Tracker.Get(runId)?.State);
            Assert.True(h.Claims.IsHeldBy(Key, runId)); // failure persistence still owns the claim
        }
        finally
        {
            store.ContinueFailure.TrySetResult();
            await h.Worker.StopAsync(CancellationToken.None);
        }
        Assert.False(h.Claims.IsHeldBy(Key, runId));
    }

    [Fact]
    public async Task Worker_marks_superseded_run_failed_without_error_log()
    {
        using var h = new Harness(source: new HeadChangingSource());
        var runId = Guid.NewGuid();
        Assert.True(h.Claims.TryClaim(Key, runId, out _));
        Assert.True(h.Queue.TryEnqueue(new ReviewRequest(runId, Key, h.Clock.GetUtcNow())).Accepted);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await h.Worker.StartAsync(cts.Token);

        for (var i = 0; i < 200 && h.Tracker.Get(runId)?.State != RunState.Failed; i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var status = h.Tracker.Get(runId);
        Assert.Equal(RunState.Failed, status?.State);
        Assert.Contains("head changed during review", status?.Detail);
        // Failed is published before failure persistence/finally cleanup. StartAsync's returned
        // task is startup, not run completion; StopAsync is the observable cleanup boundary.
        await cts.CancelAsync();
        await h.Worker.StopAsync(CancellationToken.None);
        Assert.False(h.Claims.IsHeldBy(Key, runId), "claim must be released after a superseded run");
        Assert.Empty(h.Source.PostedFindings); // nothing was published
    }
}

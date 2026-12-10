using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class RunStatusReadThroughTests
{
    private static readonly PrKey Key = new("o", "p", "r", 1);

    [Theory]
    [InlineData(true, true, RunState.Completed, 100)]
    [InlineData(false, true, RunState.Failed, 0)]
    [InlineData(false, false, RunState.Running, 0)]
    public async Task Store_read_through_retains_known_metadata_without_inventing_history(
        bool success, bool completed, RunState state, int percent)
    {
        var store = new FakeFindingStore();
        var run = new ReviewRun(Guid.NewGuid(), Key, "head", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-1), completed ? DateTimeOffset.UtcNow : null,
            success, [], Pipeline: nameof(RunKind.ReviewDraft));
        store.Runs.Add(run);
        var service = Create(new InMemoryReviewQueue(), new RunTracker(), store);
        var status = (await service.GetStatusAsync(run.Id, CancellationToken.None))!;
        Assert.Equal(state, status.State);
        Assert.Equal(percent, status.ProgressPercent);
        Assert.Equal(RunKind.ReviewDraft, status.Kind);
        Assert.Equal("head", status.HeadSha);
        Assert.Equal(run.StartedAt, status.StartedAt);
        Assert.Equal(run.CompletedAt, status.CompletedAt);
        Assert.Null(status.EnqueuedAt);
        Assert.Null(status.Trigger);
        Assert.Null(status.CurrentStage);
        Assert.Empty(status.LoadedStages);
    }

    [Fact]
    public async Task Queue_read_through_preserves_trigger_and_head_but_manual_submission_does_not_guess_head()
    {
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var service = Create(queue, tracker, new FakeFindingStore());
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow,
            HeadSha: "queued-head", Trigger: EnqueueTrigger.Discovery, Kind: RunKind.Resolve);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var status = (await service.GetStatusAsync(request.RunId, CancellationToken.None))!;
        Assert.Equal(request.HeadSha, status.HeadSha);
        Assert.Equal(request.EnqueuedAt, status.EnqueuedAt);
        Assert.Equal(request.Trigger, status.Trigger);
        Assert.Equal(request.Kind, status.Kind);
        Assert.Null(status.StartedAt);
        Assert.Equal(0, status.ProgressPercent);

        var accepted = Assert.IsType<SubmitOutcome.Accepted>(service.Submit(
            new SubmitReviewRequest("o", "p", "r", 2), RunKind.Review));
        var tracked = tracker.Get(accepted.RunId)!;
        var queued = queue.TryGetQueued(accepted.RunId)!;
        Assert.Null(tracked.HeadSha);
        Assert.Equal(queued.EnqueuedAt, tracked.EnqueuedAt);
        Assert.Equal(EnqueueTrigger.Manual, tracked.Trigger);
    }

    [Theory]
    [InlineData(false, RunState.Running)]
    [InlineData(true, RunState.Completed)]
    public async Task Claimed_queue_row_with_run_shell_reads_store_status(bool completed, RunState expectedState)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rf-claimed-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var connectionString = $"Data Source={Path.Combine(directory, "queue.db")};Pooling=False";
            await new SqliteDatabaseInitializer(connectionString).InitializeAsync(TestContext.Current.CancellationToken);
            var queue = new SqliteReviewQueue(connectionString);
            var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
            Assert.True(queue.TryEnqueue(request).Accepted);
            await foreach (var claimed in queue.ReadAllAsync(TestContext.Current.CancellationToken))
            {
                Assert.Equal(request.RunId, claimed.Request.RunId);
                break;
            }

            var store = new FakeFindingStore();
            store.Runs.Add(new ReviewRun(request.RunId, Key, "head", ReviewKind.Full,
                request.EnqueuedAt, completed ? request.EnqueuedAt.AddMinutes(1) : null, completed, []));
            var service = Create(queue, new RunTracker(), store);

            var status = (await service.GetStatusAsync(request.RunId, TestContext.Current.CancellationToken))!;

            Assert.Equal(expectedState, status.State);
            Assert.Null(status.Detail);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    [InlineData(RunKind.Resolve)]
    public async Task Failed_durable_enqueue_releases_claim_and_removes_phantom_status(RunKind kind)
    {
        var directory = Path.Combine(Path.GetTempPath(), "rf-submit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            await new SqliteDatabaseInitializer($"Data Source={Path.Combine(directory, "queue.db")};Pooling=False")
                .InitializeAsync(TestContext.Current.CancellationToken);
            var queue = new SqliteReviewQueue($"Data Source={Path.Combine(directory, "queue.db")};Pooling=False");
            Directory.Delete(directory, recursive: true);
            var tracker = new RunTracker();
            var claims = new InFlightClaims();
            var service = new RunSubmissionService(queue, tracker, claims, new FakeFindingStore(),
                TimeProvider.System, NullLogger<RunSubmissionService>.Instance);

            Assert.Throws<SqliteException>(() => service.Submit(new("o", "p", "r", 1), kind));

            Assert.False(claims.IsClaimed(Key));
            Assert.Empty(tracker.Snapshot());
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    private static RunSubmissionService Create(IReviewQueue queue, RunTracker tracker, FakeFindingStore store)
        => new(queue, tracker, new InFlightClaims(), store, TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
}

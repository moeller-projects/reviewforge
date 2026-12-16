using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DiscoveryComponentsTests
{
    private static PullRequestCandidate Candidate(int id = 1, string creator = "bob")
        => new(new("o", "p", "r", id), new(id, "title", null, "head", "base", "url", false, creator, creator),
            "main", creator, creator);

    [Theory]
    [InlineData("alice", RunKind.Review)]
    [InlineData("bob", RunKind.ReviewDraft)]
    public async Task Evaluator_returns_a_read_only_plan(string creator, RunKind expected)
    {
        var source = new FakePullRequestSource { WorkItems = [new(1, "item", "bug", null, null, "Active")] };
        var claims = new InFlightClaims();
        var candidate = Candidate(creator: creator);
        var evaluator = new DiscoveryCandidateEvaluator(source, new FakeFindingStore(), claims,
            new DiscoveryOptions { Creators = ["alice"] });

        var result = await evaluator.EvaluateAsync(candidate, CancellationToken.None);

        Assert.Equal(expected, result.Plan!.Kind);
        Assert.Null(result.Plan.Command);
        Assert.Equal(candidate, result.Plan.Candidate);
        Assert.Empty(source.Replies);
        Assert.Empty(source.GeneralComments);
        Assert.False(claims.IsClaimed(candidate.Key));
    }

    [Fact]
    public async Task Scheduler_caps_are_per_sweep_and_failed_claims_do_not_consume_them()
    {
        var source = new FakePullRequestSource();
        var claims = new InFlightClaims();
        var tracker = new RunTracker();
        var queue = new InMemoryReviewQueue();
        var scheduler = new DiscoveryRunScheduler(source, queue, tracker, claims,
            new DiscoveryOptions { MaxEnqueuesPerSweep = 1 });
        var held = Candidate();
        Assert.True(claims.TryClaim(held.Key, Guid.NewGuid(), out _));
        var first = scheduler.BeginSweep();
        Assert.Equal("review already in flight",
            (await first.ScheduleAsync(new(held, RunKind.Review, null), CancellationToken.None)).Reason);
        var accepted = await first.ScheduleAsync(new(Candidate(2), RunKind.ReviewDraft, null), CancellationToken.None);
        Assert.Equal(RunKind.ReviewDraft, accepted.Request!.Kind);
        Assert.Equal("enqueue cap reached",
            (await first.ScheduleAsync(new(Candidate(3), RunKind.Review, null), CancellationToken.None)).Reason);
        Assert.NotNull((await scheduler.BeginSweep().ScheduleAsync(new(Candidate(4), RunKind.Review, null),
            CancellationToken.None)).Request);
        Assert.Equal(2, tracker.Snapshot().Count);
        Assert.Equal(2, queue.ApproximateDepth);
    }

    [Fact]
    public async Task Queue_full_rolls_back_without_acknowledging_the_resolve_command()
    {
        var source = new FakePullRequestSource();
        var claims = new InFlightClaims();
        var tracker = new RunTracker();
        var queue = new InMemoryReviewQueue(1);
        Assert.True(queue.TryEnqueue(new(Guid.NewGuid(), Candidate(9).Key, DateTimeOffset.UtcNow)).Accepted);
        var batch = new DiscoveryRunScheduler(source, queue, tracker, claims, new()).BeginSweep();
        var candidate = Candidate();

        var result = await batch.ScheduleAsync(new(candidate, RunKind.Resolve,
            new(42, "fix", DateTimeOffset.UtcNow)), CancellationToken.None);

        Assert.Equal("queue full", result.Reason);
        Assert.False(claims.IsClaimed(candidate.Key));
        Assert.Empty(tracker.Snapshot());
        Assert.Empty(source.Replies);
    }

    [Fact]
    public async Task Acknowledgment_failure_does_not_undo_an_accepted_run()
    {
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var source = new FakePullRequestSource { AfterReply = (_, _) => throw new InvalidOperationException("reply failed") };
        var candidate = Candidate();
        var claims = new InFlightClaims();
        var batch = new DiscoveryRunScheduler(source, queue, tracker, claims, new()).BeginSweep();

        var result = await batch.ScheduleAsync(new(candidate, RunKind.Resolve,
            new(42, "fix", DateTimeOffset.UtcNow)), CancellationToken.None);

        Assert.Equal(EnqueueTrigger.ResolveCommand, result.Request!.Trigger);
        Assert.NotNull(queue.TryGetQueued(result.Request.RunId));
        Assert.Single(tracker.Snapshot());
        Assert.True(claims.IsClaimed(candidate.Key));
    }

    [Fact]
    public async Task Warmup_budget_resets_for_each_sweep()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-warmup-batches-" + Guid.NewGuid().ToString("N"));
        try
        {
            var git = new FakeGitOps();
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            var warmup = new DiscoveryWarmup(new DiscoveryOptions { WarmupEnabled = true, WarmupMaxPerSweep = 1 }, pool);
            var first = warmup.BeginSweep();
            first.Schedule(Candidate(), CancellationToken.None);
            first.Schedule(Candidate(2), CancellationToken.None);
            await first.CompleteAsync();
            Assert.Single(git.Warmups);
            var second = warmup.BeginSweep();
            second.Schedule(Candidate(3), CancellationToken.None);
            await second.CompleteAsync();
            Assert.Equal(2, git.Warmups.Count);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Cancelled_scheduling_creates_no_claim_or_tracker_entry()
    {
        var claims = new InFlightClaims();
        var tracker = new RunTracker();
        var batch = new DiscoveryRunScheduler(new FakePullRequestSource(), new InMemoryReviewQueue(), tracker, claims, new()).BeginSweep();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var candidate = Candidate();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => batch.ScheduleAsync(
            new(candidate, RunKind.ReviewDraft, null), cts.Token));
        Assert.False(claims.IsClaimed(candidate.Key));
        Assert.Empty(tracker.Snapshot());
    }
}

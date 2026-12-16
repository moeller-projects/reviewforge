using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public class DiscoveryServiceTests
{
    private static PullRequestCandidate Candidate(
        int prId,
        string branch = "main",
        string creatorId = "alice",
        string creatorName = "Alice",
        string headSha = "head",
        bool draft = false)
        => new(
            new PrKey("o", "p", "r", prId),
            new PullRequest(prId, "t", null, headSha, "base", "url", draft, creatorId, creatorName),
            branch, creatorId, creatorName);

    private static DiscoveryService Service(
        FakePullRequestSource source, FakeFindingStore store, InMemoryReviewQueue queue, RunTracker tracker,
        DiscoveryOptions? options = null, InFlightClaims? claims = null, ResolveOptions? resolveOptions = null,
        bool verifyFindings = false)
        => new(source, store, queue, tracker, claims ?? new InFlightClaims(), options ?? new DiscoveryOptions {TargetBranches = ["main"]}, new RetentionOptions(), resolveOptions: resolveOptions,
            verifyFindings: Microsoft.Extensions.Options.Options.Create(new VerifyFindingsOptions { Enabled = verifyFindings }));

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix, false)]
    [InlineData(ReviewThreadStatus.WontFix, true)]
    [InlineData(ReviewThreadStatus.ByDesign, false)]
    [InlineData(ReviewThreadStatus.ByDesign, true)]
    public async Task Sweep_excludes_decisions_from_resolve_commands_feedback_and_deferred_retries(
        ReviewThreadStatus status, bool requireCommand)
    {
        var candidate = Candidate(80);
        var published = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [],
            Threads =
            [
                new ReviewThread(42, "decision-command", status,
                    [new ThreadComment("alice", "Alice", false, "/resolve fix it", published)]),
                new ReviewThread(43, "decision-feedback", status,
                    [new ThreadComment("alice", "Alice", false, "please fix it", published)]),
            ],
        };
        var store = new FakeFindingStore();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var service = Service(source, store, queue, tracker,
            resolveOptions: new ResolveOptions
            {
                Enabled = true, AllowedAuthors = ["alice"], DiscoveryEnabled = true, RequireCommand = requireCommand,
            });

        var report = await service.RunSweepAsync(CancellationToken.None);
        Assert.Empty(report.Enqueued);
        Assert.Empty(tracker.Snapshot());
        Assert.Empty(source.Replies);

        var previousRun = Guid.NewGuid();
        await store.SaveResolveActionsAsync(candidate.Key, previousRun,
            [new ResolveAction(0, previousRun, 43, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, true, published.AddMinutes(1))], CancellationToken.None);

        report = await service.RunSweepAsync(CancellationToken.None);
        Assert.Empty(report.Enqueued);
        Assert.Empty(tracker.Snapshot());
        Assert.Empty(source.Replies);
    }

    [Theory]
    [InlineData("alice", "Alice", false, RunKind.Review)]
    [InlineData("other-id", "ALICE", false, RunKind.Review)]
    [InlineData("bob", "Bob", false, RunKind.ReviewDraft)]
    [InlineData("bob", "Bob", true, RunKind.Review)]
    public async Task Sweep_routes_creators_to_review_or_draft(string creatorId, string creatorName,
        bool allowAll, RunKind expected)
    {
        var candidate = Candidate(90, creatorId: creatorId, creatorName: creatorName);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var report = await Service(source, new FakeFindingStore(), queue, tracker,
            new DiscoveryOptions { Creators = ["alice"], AllowAllCreators = allowAll },
            verifyFindings: true).RunSweepAsync(CancellationToken.None);

        Assert.Equal(candidate.Key, Assert.Single(report.Enqueued));
        var run = Assert.Single(tracker.Snapshot());
        Assert.Equal(expected, run.Kind);
        Assert.Equal(expected, queue.TryGetQueued(run.RunId)!.Kind);
        Assert.Empty(source.Replies);
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("branch")]
    [InlineData("work-items")]
    [InlineData("claim")]
    [InlineData("cap")]
    [InlineData("backoff")]
    public async Task Discovery_drafts_preserve_filters_and_scheduling_guards(string guard)
    {
        var candidate = Candidate(92, creatorId: "bob", creatorName: "Bob",
            draft: guard == "draft", branch: guard == "branch" ? "feature/x" : "main");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = guard == "work-items" ? [] : [new WorkItem(1, "t", "bug", null, null, "Active")],
        };
        var claims = new InFlightClaims();
        if (guard == "claim") Assert.True(claims.TryClaim(candidate.Key, Guid.NewGuid(), out _));
        var store = new FakeFindingStore();
        if (guard == "backoff")
        {
            var now = DateTimeOffset.UtcNow;
            store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head", ReviewKind.Full,
                now.AddMinutes(-2), now.AddMinutes(-1), false, [], Pipeline: "ReviewDraft"));
        }
        var tracker = new RunTracker();
        var report = await Service(source, store, new InMemoryReviewQueue(), tracker,
            new DiscoveryOptions { Creators = ["alice"], MaxEnqueuesPerSweep = guard == "cap" ? 0 : 20 },
            claims, verifyFindings: true).RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Single(report.Skipped);
        Assert.Empty(tracker.Snapshot());
        Assert.Equal(guard == "claim", claims.IsClaimed(candidate.Key));
    }

    [Fact]
    public async Task Non_allowlisted_creator_cannot_trigger_resolve_instead_of_draft()
    {
        var candidate = Candidate(93, creatorId: "bob", creatorName: "Bob");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
            Threads = [new ReviewThread(1, "command", ReviewThreadStatus.Active,
                [new ThreadComment("bob", "Bob", false, "/resolve fix it", DateTimeOffset.UtcNow)])],
        };
        var tracker = new RunTracker();
        await Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), tracker,
            new DiscoveryOptions { Creators = ["alice"] },
            resolveOptions: new ResolveOptions { Enabled = true, AllowedAuthors = ["bob"] },
            verifyFindings: true).RunSweepAsync(CancellationToken.None);

        Assert.Equal(RunKind.ReviewDraft, Assert.Single(tracker.Snapshot()).Kind);
        Assert.Empty(source.Replies);
    }

    [Theory]
    [InlineData(true, "ReviewDraft", "head", true, true, false)]
    [InlineData(false, "ReviewDraft", "head", true, true, false)]
    [InlineData(true, "ReviewDraft", "old-head", true, true, true)]
    [InlineData(true, "Review", "head", true, true, true)]
    [InlineData(true, "ReviewDraft", "head", false, true, true)]
    [InlineData(true, "ReviewDraft", "head", true, false, true)]
    public async Task Sweep_draft_requires_verification_and_suppresses_only_successful_same_head_drafts(
        bool verify, string pipeline, string head, bool success, bool completed, bool enqueue)
    {
        var candidate = Candidate(91, creatorId: "bob", creatorName: "Bob");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
        };
        var store = new FakeFindingStore();
        var now = DateTimeOffset.UtcNow;
        store.Runs.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, head, ReviewKind.Full,
            now.AddHours(-2), completed ? now.AddHours(-1) : null, success, [], Pipeline: pipeline));
        var tracker = new RunTracker();
        var report = await Service(source, store, new InMemoryReviewQueue(), tracker,
            new DiscoveryOptions { Creators = ["alice"] }, verifyFindings: verify)
            .RunSweepAsync(CancellationToken.None);

        Assert.Equal(enqueue ? 1 : 0, report.Enqueued.Count);
        Assert.Equal(enqueue ? 1 : 0, tracker.Snapshot().Count);
        if (!enqueue)
            Assert.Contains(report.Skipped, s => s.Reason == (verify
                ? "head already reviewed" : "draft reviews require finding verification"));
    }

    [Fact]
    public async Task Sweep_enqueues_new_author_resolve_command_with_resolve_trigger()
    {
        var candidate = Candidate(7, creatorId: "alice");
        var published = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [],
            Threads =
            [
                new ReviewThread(42, "comment", ReviewThreadStatus.Active,
                    [new ThreadComment("alice", "Alice", false, "/resolve fix it", published)]),
            ],
        };
        var store = new FakeFindingStore();
        store.Runs.Add(new ReviewRun(
            Guid.NewGuid(), candidate.Key, candidate.Pr.SourceCommitSha, ReviewKind.Full,
            published.AddMinutes(-10), published.AddMinutes(-5), true, [],
            Pipeline: RunKind.Resolve.ToString(), LastObservedCommentAt: published.AddMinutes(-1)));
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var service = Service(
            source, store, queue, tracker,
            resolveOptions: new ResolveOptions {Enabled = true, AllowedAuthors = ["alice"], RequireCommand = true});

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal([candidate.Key], report.Enqueued);
        var run = Assert.Single(tracker.Snapshot());
        Assert.Equal(RunKind.Resolve, run.Kind);
        Assert.Equal(EnqueueTrigger.ResolveCommand, queue.TryGetQueued(run.RunId)?.Trigger);
        Assert.Equal(RunKind.Resolve, queue.TryGetQueued(run.RunId)?.Kind);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Sweep_ignores_retired_fixit_only_comment_on_reviewed_head(bool requireCommand, bool botAcknowledged)
    {
        var candidate = Candidate(76, creatorId: "alice");
        var watermark = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
            Threads =
            [
                new ReviewThread(44, "existing", ReviewThreadStatus.Active,
                    botAcknowledged
                        ? [
                            new ThreadComment("alice", "Alice", false, "  /FiXiT please quote this", watermark.AddMinutes(1)),
                            new ThreadComment("bot", "ReviewForge", true, "Retired command ignored", watermark.AddMinutes(2)),
                        ]
                        : [new ThreadComment("alice", "Alice", false, "  /FiXiT please quote this", watermark.AddMinutes(1))]),
            ],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, candidate.Pr.SourceCommitSha,
                watermark, [], LastObservedCommentAt: watermark),
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();

        var report = await Service(
            source, store, queue, tracker,
            resolveOptions: new ResolveOptions
            {
                Enabled = true,
                AllowedAuthors = ["alice"],
                DiscoveryEnabled = true,
                RequireCommand = requireCommand,
            }).RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Empty(tracker.Snapshot());
        Assert.Contains(report.Skipped, skip => skip.Reason == "head already reviewed");
    }

    [Theory]
    [InlineData(false, RunKind.Resolve)]
    [InlineData(true, RunKind.Review)]
    public async Task Sweep_treats_fixitnow_as_unrelated_comment_text(bool requireCommand, RunKind expectedKind)
    {
        var candidate = Candidate(77, creatorId: "alice");
        var watermark = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
            Threads =
            [
                new ReviewThread(44, null, ReviewThreadStatus.Active,
                    [new ThreadComment("alice", "Alice", false, "/fixitnow please quote this", watermark)]),
            ],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, candidate.Pr.SourceCommitSha,
                watermark.AddMinutes(-1), [], LastObservedCommentAt: watermark.AddMinutes(-1)),
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var report = await Service(source, store, queue, tracker,
            resolveOptions: new ResolveOptions
            {
                Enabled = true,
                AllowedAuthors = ["alice"],
                DiscoveryEnabled = true,
                RequireCommand = requireCommand,
            }).RunSweepAsync(CancellationToken.None);

        Assert.Equal([candidate.Key], report.Enqueued);
        var run = Assert.Single(tracker.Snapshot());
        Assert.Equal(expectedKind, run.Kind);
        Assert.Equal(expectedKind, queue.TryGetQueued(run.RunId)?.Kind);
    }

    [Fact]
    public async Task Sweep_require_command_skips_plain_new_human_comments()
    {
        var candidate = Candidate(79, creatorId: "alice");
        var published = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [],
            Threads =
            [
                new ReviewThread(44, null, ReviewThreadStatus.Active,
                    [new ThreadComment("alice", "Alice", false, "please fix this", published)]),
            ],
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();

        var report = await Service(
            source, new FakeFindingStore(), queue, tracker,
            resolveOptions: new ResolveOptions
            {
                Enabled = true,
                AllowedAuthors = ["alice"],
                DiscoveryEnabled = true,
                RequireCommand = true,
            }).RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Empty(tracker.Snapshot());
    }

    [Fact]
    public async Task Sweep_skips_same_head_when_only_new_system_event_exists()
    {
        var candidate = Candidate(77, creatorId: "lukas", creatorName: "Lukas");
        var watermark = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
            Threads =
            [
                new ReviewThread(10, null, ReviewThreadStatus.Active,
                    [new ThreadComment("lukas", "Lukas", ThreadCommentOrigin.System, "voted -5", watermark.AddMinutes(1))]),
            ],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, candidate.Pr.SourceCommitSha,
                watermark, [], LastObservedCommentAt: watermark),
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();

        var report = await Service(source, store, queue, tracker).RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Empty(tracker.Snapshot());
    }

    [Fact]
    public async Task Sweep_enqueues_same_head_when_shared_identity_posts_plain_text()
    {
        var candidate = Candidate(78, creatorId: "lukas", creatorName: "Lukas");
        var watermark = DateTimeOffset.UtcNow;
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "Active")],
            Threads =
            [
                new ReviewThread(11, null, ReviewThreadStatus.Active,
                [
                    new ThreadComment("lukas", "Lukas", ThreadCommentOrigin.Human, "non issue", watermark.AddMinutes(1)),
                    new ThreadComment("lukas", "Lukas", ThreadCommentOrigin.System, "voted -5", watermark.AddMinutes(2)),
                ]),
            ],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, candidate.Pr.SourceCommitSha,
                watermark, [], LastObservedCommentAt: watermark),
        };
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();

        var report = await Service(source, store, queue, tracker).RunSweepAsync(CancellationToken.None);

        Assert.Equal([candidate.Key], report.Enqueued);
    }

    [Fact]
    public async Task Sweep_requeues_deferred_action_without_new_human_comment()
    {
        var candidate = Candidate(8, creatorId: "alice");
        var watermark = DateTimeOffset.UtcNow;
        var requestAt = watermark.AddMinutes(-2);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [],
            Threads =
            [
                new ReviewThread(43, "comment", ReviewThreadStatus.Active,
                [
                    new ThreadComment("alice", "Alice", false, "please fix this", requestAt),
                    new ThreadComment("bot", "ReviewForge", true, "Deferred to next run", watermark.AddMinutes(1)),
                ]),
            ],
        };
        var store = new FakeFindingStore();
        var run = Guid.NewGuid();
        await store.SaveRunAsync(new ReviewRun(
                run, candidate.Key, candidate.Pr.SourceCommitSha, ReviewKind.Full,
                watermark.AddMinutes(-10), watermark, true, [], LastObservedCommentAt: watermark, Pipeline: "Resolve"),
            CancellationToken.None);
        await store.SaveResolveActionsAsync(candidate.Key, run,
        [
            new ResolveAction(0, run, 43, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, true, watermark.AddMinutes(1))
        ], CancellationToken.None);
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var service = Service(source, store, queue, tracker,
            resolveOptions: new ResolveOptions {Enabled = true, AllowedAuthors = ["alice"], DiscoveryEnabled = true, RequireCommand = true});

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal([candidate.Key], report.Enqueued);
        var queued = queue.TryGetQueued(Assert.Single(tracker.Snapshot()).RunId);
        Assert.NotNull(queued);
        Assert.Equal(RunKind.Resolve, queued.Kind);
        Assert.Equal(EnqueueTrigger.Discovery, queued.Trigger);
    }

    [Fact]
    public async Task Sweep_skips_draft_branch_and_creator_but_enqueues_survivor()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests =
            [
                Candidate(1, draft: true),
                Candidate(2, branch: "feature/x"),
                Candidate(3, creatorId: "mallory", creatorName: "Mallory"),
                Candidate(4),
            ],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var options = new DiscoveryOptions {TargetBranches = ["main"], Creators = ["alice"]};
        var service = Service(source, store, queue, tracker, options);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(4, report.Candidates);
        Assert.Equal(1, report.Interesting);
        Assert.Equal(new PrKey("o", "p", "r", 4), Assert.Single(report.Enqueued));
        Assert.Equal(3, report.Skipped.Count);
        Assert.Contains(report.Skipped, s => s.Reason == "draft");
        Assert.Contains(report.Skipped, s => s.Reason == "target branch 'feature/x' not in filter");
        Assert.Contains(report.Skipped, s => s.Reason == "draft reviews require finding verification");
    }

    [Fact]
    public async Task Sweep_skips_pr_already_in_flight()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1), Candidate(2)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(new PrKey("o", "p", "r", 1), Guid.NewGuid(), out _));
        var service = Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), claims: claims);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(new PrKey("o", "p", "r", 2), Assert.Single(report.Enqueued));
        Assert.Contains(report.Skipped, s => s.Reason == "review already in flight");
    }

    [Fact]
    public async Task Work_items_are_fetched_only_for_metadata_survivors()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1, draft: true), Candidate(2)],
            WorkItems = [],
        };
        var store = new FakeFindingStore();
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(1, source.WorkItemFetches);
        Assert.Contains(report.Skipped, s => s.Reason == "draft");
        Assert.Contains(report.Skipped, s => s.Reason == "no linked work items");
        Assert.Empty(report.Enqueued);
    }

    [Fact]
    public async Task Already_reviewed_head_is_skipped_by_store_precheck()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, "head-42", DateTimeOffset.UtcNow, []),
        };
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(1, store.LastRunFetches);
        Assert.Contains(report.Skipped, s => s.Reason == "head already reviewed");
        Assert.Empty(report.Enqueued);
    }

    [Fact]
    public async Task Sweep_skips_failing_head_within_backoff()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head-42", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-11), DateTimeOffset.UtcNow.AddMinutes(-10), false, []));
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Contains(report.Skipped, s => s.Reason.Contains("backoff"));
    }

    [Fact]
    public async Task Sweep_skips_head_whose_fetch_failures_are_headless()
    {
        // P2-33: manual submits carry HeadSha = null, so a fetch-stage failure persists an
        // empty head. Those failures must back off a discovery submit of any real head.
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-11), DateTimeOffset.UtcNow.AddMinutes(-10), false, []));
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Contains(report.Skipped, s => s.Reason.Contains("backoff"));
    }

    [Fact]
    public async Task In_flight_claim_wins_over_backoff_attribution()
    {
        // Both conditions apply: the head failed AND a run is in flight. The cheap, correct
        // reason must win the skip attribution — "already in flight", never "head failing"
        // — so the head-failing-backoff metric reflects only real failures (P1-12).
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head-42", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-11), DateTimeOffset.UtcNow.AddMinutes(-10), false, []));
        var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(candidate.Key, Guid.NewGuid(), out _));
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker(), claims: claims);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        var skip = Assert.Single(report.Skipped);
        Assert.Equal("review already in flight", skip.Reason);
        Assert.Equal("already-in-flight", DiscoveryService.NormalizeReason(skip.Reason));
    }

    [Fact]
    public async Task Sweep_enqueues_same_head_pr_with_new_human_comments()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var completedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        source.Threads.Add(new ReviewThread(1, "k", ReviewThreadStatus.Active,
            [new ThreadComment("u", "human", false, "why?", completedAt.AddMinutes(1))]));
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, "head-42", completedAt, []),
        };
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
        Assert.Equal(1, source.ThreadFetches);
    }

    [Fact]
    public async Task Sweep_skips_same_head_pr_without_new_comments()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var completedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        source.Threads.Add(new ReviewThread(1, "k", ReviewThreadStatus.Active,
            [new ThreadComment("u", "human", false, "why?", completedAt.AddMinutes(-1))]));
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, "head-42", completedAt, []),
        };
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Contains(report.Skipped, s => s.Reason == "head already reviewed");
    }

    [Fact]
    public async Task Sweep_does_not_fetch_threads_for_new_head()
    {
        var candidate = Candidate(1, headSha: "new-head");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore
        {
            LastRun = new PriorRun(candidate.Key, "old-head", DateTimeOffset.UtcNow.AddMinutes(-5), []),
        };
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
        Assert.Equal(0, source.ThreadFetches);
    }

    [Fact]
    public async Task Sweep_enqueues_failing_head_after_backoff_elapsed()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head-42", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddHours(-3), DateTimeOffset.UtcNow.AddHours(-2), false, []));
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
    }

    [Fact]
    public async Task Sweep_enqueues_after_success_resets_streak()
    {
        var candidate = Candidate(1, headSha: "head-42");
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [candidate],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head-42", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-6), DateTimeOffset.UtcNow.AddMinutes(-5), true, []));
        store.RecentRuns.Add(new ReviewRun(Guid.NewGuid(), candidate.Key, "head-42", ReviewKind.Full,
            DateTimeOffset.UtcNow.AddMinutes(-16), DateTimeOffset.UtcNow.AddMinutes(-15), false, []));
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
    }

    [Fact]
    public async Task Enqueue_cap_reports_extra_candidates_as_skipped()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1), Candidate(2), Candidate(3)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        var service = Service(source, store, new InMemoryReviewQueue(), new RunTracker(),
            new DiscoveryOptions {TargetBranches = ["main"], MaxEnqueuesPerSweep = 2});

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(3, report.Interesting);
        Assert.Equal(2, report.Enqueued.Count);
        Assert.Contains(report.Skipped, s => s.Reason == "enqueue cap reached");
    }

    [Fact]
    public async Task Enqueued_run_is_tracked_as_queued()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var service = Service(source, store, queue, tracker);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
        await foreach (var delivery in queue.ReadAllAsync(CancellationToken.None))
        {
            Assert.Equal(RunState.Queued, tracker.Get(delivery.Request.RunId)!.State);
            break;
        }
    }

    [Fact]
    public async Task Sweep_skips_candidates_when_queue_is_full_and_releases_claim()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1), Candidate(2)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var queue = new InMemoryReviewQueue(capacity: 1);
        var claims = new InFlightClaims();
        var tracker = new RunTracker();
        var service = Service(source, new FakeFindingStore(), queue, tracker, claims: claims);

        var report = await service.RunSweepAsync(CancellationToken.None);

        // The candidates race for the single slot (parallel fan-out); whichever one loses
        // the queue must be the skipped one, with its claim released and no tracker entry.
        Assert.Single(report.Enqueued);
        var skippedEntry = Assert.Single(report.Skipped);
        Assert.Equal("queue full", skippedEntry.Reason);
        Assert.True(claims.TryClaim(skippedEntry.Pr, Guid.NewGuid(), out _), "the loser's claim must be released");
        Assert.Equal(RunState.Queued, Assert.Single(tracker.Snapshot()).State);
    }

    [Fact]
    public async Task Canceled_sweep_does_not_claim_discovery()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var claims = new InFlightClaims();
        var service = Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), claims: claims);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunSweepAsync(cts.Token));
        Assert.True(claims.TryClaim(new PrKey("o", "p", "r", 1), Guid.NewGuid(), out _));
    }

    [Fact]
    public void NormalizeReason_maps_known_reasons_to_bounded_buckets()
    {
        Assert.Equal("draft", DiscoveryService.NormalizeReason("draft"));
        Assert.Equal("draft-verification-disabled", DiscoveryService.NormalizeReason("draft reviews require finding verification"));
        Assert.Equal("target-branch-not-watched", DiscoveryService.NormalizeReason("target branch 'feature/x' not in filter"));
        Assert.Equal("creator-not-allowlisted", DiscoveryService.NormalizeReason("creator 'mallory' not in filter"));
        Assert.Equal("no-linked-work-items", DiscoveryService.NormalizeReason("no linked work items"));
        Assert.Equal("head-already-reviewed", DiscoveryService.NormalizeReason("head already reviewed"));
        Assert.Equal("head-failing-backoff", DiscoveryService.NormalizeReason("head failing; backoff until 2026-01-01T00:00:00Z"));
        Assert.Equal("enqueue-cap-reached", DiscoveryService.NormalizeReason("enqueue cap reached"));
        Assert.Equal("already-in-flight", DiscoveryService.NormalizeReason("review already in flight"));
        Assert.Equal("queue-full", DiscoveryService.NormalizeReason("queue full"));
    }

    [Fact]
    public void NormalizeReason_slugs_unknown_reasons()
    {
        Assert.Equal("some-unknown-reason", DiscoveryService.NormalizeReason("some unknown reason!"));
    }

    [Fact]
    public async Task Sweep_fetches_work_items_concurrently()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = Enumerable.Range(1, 8).Select(i => Candidate(i)).ToList(),
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
            WorkItemBarrier = new Barrier(4),
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], MaxDegreeOfParallelism = 4};
        var service = Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), options);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(8, report.Enqueued.Count); // barrier trips only with >=4 in flight
    }

    [Fact]
    public async Task Enqueue_cap_is_exact_under_concurrency()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = Enumerable.Range(1, 10).Select(i => Candidate(i)).ToList(),
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], MaxEnqueuesPerSweep = 3, MaxDegreeOfParallelism = 8};
        var service = Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), options);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(3, report.Enqueued.Count);
        Assert.Equal(7, report.Skipped.Count(s => s.Reason == "enqueue cap reached"));
    }

    [Fact]
    public async Task In_flight_claims_are_respected_concurrently()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = Enumerable.Range(1, 6).Select(i => Candidate(i)).ToList(),
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(new PrKey("o", "p", "r", 1), Guid.NewGuid(), out _));
        Assert.True(claims.TryClaim(new PrKey("o", "p", "r", 2), Guid.NewGuid(), out _));
        var options = new DiscoveryOptions {TargetBranches = ["main"], MaxDegreeOfParallelism = 8};
        var service = Service(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), options, claims);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(4, report.Enqueued.Count);
        Assert.Equal(2, report.Skipped.Count(s => s.Reason == "review already in flight"));
    }
}

public class DiscoverySweepWorkerTests
{
    private static PullRequestCandidate Candidate(int prId, bool draft = false)
        => new(
            new PrKey("o", "p", "r", prId),
            new PullRequest(prId, "t", null, "head", "base", "url", IsDraft: draft, "alice", "Alice"),
            "main", "alice", "Alice");

    // Named CreateService: inside namespace ReviewForge.Service.Tests an unqualified `Service`
    // binds to the parent namespace, not a method.
    private static DiscoveryService CreateService(
        FakePullRequestSource source, FakeFindingStore store, InMemoryReviewQueue queue, RunTracker tracker,
        DiscoveryOptions? options = null)
        => new(source, store, queue, tracker, new InFlightClaims(), options ?? new DiscoveryOptions {TargetBranches = ["main"]}, new RetentionOptions());

    [Fact]
    public async Task Faulting_candidate_is_isolated_as_a_skip_and_others_still_enqueue()
    {
        var source = new FaultingWorkItemsSource(faultPrId: 1)
        {
            OpenPullRequests = [Candidate(1), Candidate(2)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], MaxDegreeOfParallelism = 4};
        var service = CreateService(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), options);

        var report = await service.RunSweepAsync(CancellationToken.None);

        // The sweep itself succeeds; the faulting candidate is a skip, never a sweep failure.
        var faulted = Assert.Single(report.Skipped, s => s.Pr.PrId == 1);
        Assert.StartsWith("error:", faulted.Reason, StringComparison.Ordinal);
        Assert.Equal(new PrKey("o", "p", "r", 2), Assert.Single(report.Enqueued));
    }

    [Fact]
    public async Task Report_ordering_is_deterministic_regardless_of_completion_order()
    {
        // Sweep A gates PR 2's work-item fetch behind PR 1's; sweep B swaps the gate. The
        // completion order differs, so an order leak would surface as differing reports.
        var reportA = await RunGatedSweepAsync(gatedPrId: 2, releasePrId: 1);
        var reportB = await RunGatedSweepAsync(gatedPrId: 1, releasePrId: 2);

        Assert.Equal(
            reportA.Enqueued.Select(k => k.PrId).ToList(),
            reportB.Enqueued.Select(k => k.PrId).ToList());
        Assert.Equal(
            reportA.Skipped.Select(s => (s.Pr.PrId, s.Reason)).ToList(),
            reportB.Skipped.Select(s => (s.Pr.PrId, s.Reason)).ToList());
        Assert.True(reportA.Enqueued.Select(k => k.PrId).SequenceEqual(reportA.Enqueued.Select(k => k.PrId).OrderBy(id => id)));
    }

    private static async Task<DiscoveryReport> RunGatedSweepAsync(int gatedPrId, int releasePrId)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new GatedWorkItemsSource(async key =>
        {
            if (key.PrId == releasePrId)
            {
                release.TrySetResult();
            }

            if (key.PrId == gatedPrId)
            {
                await release.Task;
            }
        })
        {
            // Discovery order deliberately reversed relative to PrId, too; the draft PR is a
            // phase-1 skip so the skipped list also has to come out of the deterministic sort.
            OpenPullRequests = [Candidate(2), Candidate(3, draft: true), Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], MaxDegreeOfParallelism = 4};
        var service = CreateService(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), options);
        return await service.RunSweepAsync(CancellationToken.None);
    }

    /// <summary>Throws from the work-item fetch for one PR; other PRs behave normally.</summary>
    private sealed class FaultingWorkItemsSource(int faultPrId) : FakePullRequestSource
    {
        public override Task<IReadOnlyList<WorkItem>> GetLinkedWorkItemsAsync(PrKey pr, CancellationToken ct)
            => pr.PrId == faultPrId
                ? throw new InvalidOperationException("boom")
                : base.GetLinkedWorkItemsAsync(pr, ct);
    }

    /// <summary>Runs a per-PR hook before the work-item fetch so tests can force completion order.</summary>
    private sealed class GatedWorkItemsSource(Func<PrKey, Task> beforeWorkItems) : FakePullRequestSource
    {
        public override async Task<IReadOnlyList<WorkItem>> GetLinkedWorkItemsAsync(PrKey pr, CancellationToken ct)
        {
            await beforeWorkItems(pr);
            return await base.GetLinkedWorkItemsAsync(pr, ct);
        }
    }

    [Fact]
    public async Task Warmup_prefetches_mirror_for_each_accepted_enqueue_when_enabled()
    {
        var git = new RecordingGitOps();
        var pool = NewPool(git);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1), Candidate(2)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], WarmupEnabled = true};
        var service = new DiscoveryService(
            source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), options, new RetentionOptions(), pool);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(2, report.Enqueued.Count);
        Assert.Equal(2, git.WarmupCalls.Count);
        Assert.All(git.WarmupCalls, c =>
        {
            Assert.Contains($"{Path.DirectorySeparatorChar}mirror{Path.DirectorySeparatorChar}", c.Path);
            Assert.Equal("url", c.CloneUrl);
            Assert.Equal("base", c.Base);
            Assert.Equal("head", c.Head);
        });
    }

    [Fact]
    public async Task Warmup_is_disabled_by_default_and_issues_zero_git_calls()
    {
        var git = new RecordingGitOps();
        var pool = NewPool(git);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var service = new DiscoveryService(
            source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), new DiscoveryOptions {TargetBranches = ["main"]}, new RetentionOptions(), pool);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
        Assert.Empty(git.WarmupCalls);
    }

    [Fact]
    public async Task Warmup_is_capped_per_sweep()
    {
        var git = new RecordingGitOps();
        var pool = NewPool(git);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1), Candidate(2), Candidate(3)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], WarmupEnabled = true, WarmupMaxPerSweep = 2};
        var service = new DiscoveryService(
            source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), options, new RetentionOptions(), pool);

        await service.RunSweepAsync(CancellationToken.None);

        Assert.Equal(2, git.WarmupCalls.Count);
    }

    [Fact]
    public async Task Warmup_failure_does_not_fail_the_sweep()
    {
        var git = new RecordingGitOps {ThrowOnWarmup = true};
        var pool = NewPool(git);
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], WarmupEnabled = true};
        var service = new DiscoveryService(
            source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), options, new RetentionOptions(), pool);

        var report = await service.RunSweepAsync(CancellationToken.None);

        // The run's own fetch remains the correctness path; the enqueue is unaffected.
        Assert.Single(report.Enqueued);
        Assert.Single(git.WarmupCalls);
    }

    [Fact]
    public async Task Warmup_skips_heads_that_already_have_a_checkout()
    {
        var git = new RecordingGitOps();
        var pool = NewPool(git);
        using (var lease = await pool.AcquireAsync("r", "url", "base", "head", CancellationToken.None))
        {
            Assert.False(string.IsNullOrEmpty(lease.Path));
        }

        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)], // head "head", repository "r" — the acquired key
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], WarmupEnabled = true};
        var service = new DiscoveryService(
            source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), options, new RetentionOptions(), pool);

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Single(report.Enqueued);
        Assert.Empty(git.WarmupCalls); // checkout already existed: nothing to prefetch
    }

    private static RepoCheckoutPool NewPool(RecordingGitOps git)
        => new(git, new FakeWorkspaceFs(), Path.Combine(Path.GetTempPath(), $"rf-warmup-{Guid.NewGuid():N}"));

    private sealed class RecordingGitOps : FakeGitOps
    {
        public List<(string Path, string CloneUrl, string Base, string Head)> WarmupCalls { get; } = [];
        public bool ThrowOnWarmup { get; init; }

        public override Task WarmupMirrorAsync(string mirrorPath, string cloneUrl, string baseSha, string headSha, string? pat, CancellationToken ct)
        {
            WarmupCalls.Add((mirrorPath, cloneUrl, baseSha, headSha));
            return ThrowOnWarmup
                ? throw new InvalidOperationException("warmup boom")
                : base.WarmupMirrorAsync(mirrorPath, cloneUrl, baseSha, headSha, pat, ct);
        }
    }

    [Fact]
    public async Task Enqueue_throw_rolls_back_claim_and_tracker_entry()
    {
        // A durable queue can throw from TryEnqueue (database/I/O/constraint): the
        // candidate must be reported as a plain skip, with no orphan claim and no
        // permanent Queued tracker entry for a run that never entered the queue.
        var queue = new ThrowingQueue();
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var service = new DiscoveryService(
            source, new FakeFindingStore(), queue, tracker,
            claims, new DiscoveryOptions {TargetBranches = ["main"]}, new RetentionOptions());

        var report = await service.RunSweepAsync(CancellationToken.None);

        Assert.Empty(report.Enqueued);
        Assert.Contains(report.Skipped, s => s.Reason == "enqueue failed");
        Assert.Empty(tracker.Snapshot()); // nothing left Running/Queued
    }

    private sealed class ThrowingQueue : IReviewQueue
    {
        public int Capacity => 100;
        public int ApproximateDepth => 0;
        public EnqueueResult TryEnqueue(ReviewRequest request) => throw new InvalidOperationException("db down");

        public async IAsyncEnumerable<ClaimedReviewRequest> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public bool Acknowledge(QueueLease lease) => false;

        public QueueLease? RenewClaim(QueueLease lease) => null;
        public ReviewRequest? TryGetQueued(Guid runId) => null;
        public QueueRunSnapshot? TryGetByRunId(Guid runId) => null;
        public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<QueueRunSnapshot>>([]);
    }

    [Fact]
    public async Task Worker_is_disabled_when_no_interval()
    {
        var source = new FakePullRequestSource();
        var options = new DiscoveryOptions {TargetBranches = ["main"], SweepInterval = null};
        var service = new DiscoveryService(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(), options, new RetentionOptions());
        var worker = new DiscoverySweepWorker(service, options, NullLogger<DiscoverySweepWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await worker.StartAsync(cts.Token);
        await worker.StopAsync(CancellationToken.None);

        Assert.Equal(0, source.OpenPullRequestsFetches);
    }

    [Fact]
    public async Task Worker_sweeps_on_tick_and_enqueues()
    {
        var source = new FakePullRequestSource
        {
            OpenPullRequests = [Candidate(1)],
            WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")],
        };
        var store = new FakeFindingStore();
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var options = new DiscoveryOptions {TargetBranches = ["main"], SweepInterval = TimeSpan.FromMilliseconds(50)};
        var service = new DiscoveryService(source, store, queue, tracker, new InFlightClaims(), options, new RetentionOptions());
        var worker = new DiscoverySweepWorker(service, options, NullLogger<DiscoverySweepWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = worker.StartAsync(cts.Token);

        await foreach (var delivery in queue.ReadAllAsync(CancellationToken.None))
        {
            Assert.Equal(RunState.Queued, tracker.Get(delivery.Request.RunId)!.State);
            break;
        }

        Assert.True(source.OpenPullRequestsFetches > 0);
        await cts.CancelAsync();
        try
        {
            await workerTask;
        }
        catch (OperationCanceledException)
        {
        }

        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Worker_logs_and_continues_when_a_sweep_fails()
    {
        var source = new FakePullRequestSource
        {
            ThrowOnGetOpenPullRequests = new InvalidOperationException("sweep failed"),
        };
        var options = new DiscoveryOptions {TargetBranches = ["main"], SweepInterval = TimeSpan.FromMilliseconds(25)};
        var worker = new DiscoverySweepWorker(
            new DiscoveryService(source, new FakeFindingStore(), new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(), options, new RetentionOptions()),
            options,
            NullLogger<DiscoverySweepWorker>.Instance);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await worker.StartAsync(cts.Token);
        while (source.OpenPullRequestsFetches == 0)
        {
            await Task.Delay(10, CancellationToken.None);
        }

        await cts.CancelAsync();
        await worker.StopAsync(CancellationToken.None);
        Assert.True(source.OpenPullRequestsFetches > 0);
    }

    [Fact]
    public async Task Sweep_tail_prunes_store_with_retention_options()
    {
        var store = new FakeFindingStore();
        var retention = new RetentionOptions {Days = 7, MinRunsPerPr = 2};
        var now = new DateTimeOffset(2026, 9, 17, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var service = new DiscoveryService(
            new FakePullRequestSource(), store, new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), new DiscoveryOptions {TargetBranches = ["main"]}, retention,
            clock: clock);

        await service.RunSweepAsync(CancellationToken.None);

        var call = Assert.Single(store.PruneCalls);
        Assert.Equal(now.AddDays(-7), call.OlderThan);
        Assert.Equal(2, call.MinRunsPerPr);
    }

    [Fact]
    public async Task Sweep_prune_is_throttled_to_once_per_hour()
    {
        var store = new FakeFindingStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 17, 12, 0, 0, TimeSpan.Zero));
        var service = new DiscoveryService(
            new FakePullRequestSource(), store, new InMemoryReviewQueue(), new RunTracker(),
            new InFlightClaims(), new DiscoveryOptions {TargetBranches = ["main"]}, new RetentionOptions(),
            clock: clock);

        await service.RunSweepAsync(CancellationToken.None);
        await service.RunSweepAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromMinutes(59));
        await service.RunSweepAsync(CancellationToken.None);
        Assert.Single(store.PruneCalls);

        clock.Advance(TimeSpan.FromMinutes(2));
        await service.RunSweepAsync(CancellationToken.None);
        Assert.Equal(2, store.PruneCalls.Count);
    }
}

[Collection("ReviewForge service host")]
public class DiscoveryEndpointTests : IAsyncLifetime
{
    private readonly ReviewForgeFactory _Factory = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _Factory.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Discover_enqueues_survivor_and_reports()
    {
        var candidate = new PullRequestCandidate(
            new PrKey("o", "p", "r", 99),
            new PullRequest(99, "t", null, "head-99", "base", "url", IsDraft: false, "alice", "Alice"),
            "main", "alice", "Alice");
        _Factory.Source.OpenPullRequests = [candidate];
        _Factory.Source.WorkItems = [new WorkItem(1, "t", "bug", null, null, "New")];

        var response = await _Factory.CreateClient().PostAsync("/reviews/discover", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var report = await response.Content.ReadFromJsonAsync<DiscoveryReport>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(report);
        Assert.Equal(1, report.Candidates);
        Assert.Equal(1, report.Interesting);
        Assert.Equal(candidate.Key, Assert.Single(report.Enqueued));
        Assert.Empty(report.Skipped);
    }
}
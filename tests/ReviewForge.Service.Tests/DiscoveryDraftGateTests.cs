using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class DiscoveryDraftGateTests
{
    [Theory]
    [InlineData(EnqueueTrigger.Discovery, "head-sha", true, true, "ReviewDraft", true)]
    [InlineData(EnqueueTrigger.Manual, "head-sha", true, true, "ReviewDraft", false)]
    [InlineData(EnqueueTrigger.Discovery, "old-head", true, true, "ReviewDraft", false)]
    [InlineData(EnqueueTrigger.Discovery, "head-sha", false, true, "ReviewDraft", false)]
    [InlineData(EnqueueTrigger.Discovery, "head-sha", true, false, "ReviewDraft", false)]
    [InlineData(EnqueueTrigger.Discovery, "head-sha", true, true, "Review", false)]
    public async Task Gate_rechecks_late_draft_completion_against_fetched_head_under_claim(
        EnqueueTrigger trigger, string priorHead, bool success, bool completed, string pipeline, bool skip)
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "rf-draft-gate-" + Guid.NewGuid().ToString("N"));
        var source = new FakePullRequestSource { WorkItems = [new(1, "item", "bug", null, null, "Active")] };
        var candidate = new PullRequestCandidate(new("o", "p", "r", 1),
            source.Pr with { SourceCommitSha = "queued-head" }, "main", "bob", "Bob");
        var store = new FakeFindingStore();
        var claims = new InFlightClaims();
        var options = new DiscoveryOptions { Creators = ["alice"] };
        var evaluator = new DiscoveryCandidateEvaluator(source, store, claims, options);
        var assessed = await evaluator.EvaluateAsync(candidate, ct);
        Assert.Equal(RunKind.ReviewDraft, assessed.Plan!.Kind);

        // Another run finishes after assessment, before this run acquires its PR claim.
        var now = DateTimeOffset.UtcNow;
        await store.SaveRunAsync(new(Guid.NewGuid(), candidate.Key, priorHead, ReviewKind.Full,
            now.AddMinutes(-1), completed ? now : null, success, [], Pipeline: pipeline), ct);
        var queue = new InMemoryReviewQueue();
        var scheduler = new DiscoveryRunScheduler(source, queue, new RunTracker(), claims, options);
        var scheduled = await scheduler.BeginSweep().ScheduleAsync(assessed.Plan, ct);
        var request = scheduled.Request! with { Trigger = trigger };
        Assert.True(claims.IsHeldBy(candidate.Key, request.RunId));
        Assert.NotEqual(source.Pr.SourceCommitSha, request.HeadSha);

        try
        {
            Directory.CreateDirectory(Path.Combine(root, "findings"));
            var chat = new ScriptedChatClient();
            var builder = PipelineBuilderTestFactory.Create(source, store, new FakeGitOps(),
                new FakeChatClientFactory(chat), root);
            using var context = new ReviewContext(candidate.Key, request.EnqueuedAt, request.RunId)
            {
                RunKind = request.Kind, Trigger = request.Trigger,
                PublishGuard = () => claims.IsHeldBy(candidate.Key, request.RunId),
            };

            await builder.Build(request.Kind, request, context).RunAsync(context, ct);

            Assert.Equal(skip, context.Terminated);
            Assert.Equal(!skip, context.Gate!.ShouldReview);
            Assert.Equal(source.Pr.SourceCommitSha, context.RequirePullRequest().SourceCommitSha);
            if (skip)
            {
                Assert.Equal("head already reviewed", context.TerminationReason);
                Assert.Null(await store.GetRunAsync(request.RunId, ct));
                Assert.Null(context.Reasoning.Result);
            }
            else
            {
                var run = await store.GetRunAsync(request.RunId, ct);
                Assert.NotNull(run);
                Assert.True(run.Success);
                Assert.Equal(nameof(RunKind.ReviewDraft), run.Pipeline);
            }
            Assert.Equal(0, chat.Calls);
            Assert.Empty(source.PostedFindings);
            Assert.Empty(source.GeneralComments);
            Assert.Empty(source.Replies);
            Assert.Empty(source.Votes);
        }
        finally
        {
            claims.Release(candidate.Key, request.RunId);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}

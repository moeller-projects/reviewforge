using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Stage 2: decide whether the PR requires a review; terminate gracefully when not.</summary>
public sealed class ReviewGateStage(TimeProvider? clock = null, ILogger<ReviewGateStage>? logger = null) : IReviewStage
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;

    public string Name => "review-gate";


    public Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var pr = ctx.RequirePullRequest();
        // Manual drafts may inspect draft PRs; discovery drafts still reject them.
        // Ordinary-review coverage never suppresses drafts; discovery checks draft coverage before enqueue.
        ctx.Gate = ctx.RunKind == RunKind.ReviewDraft && ctx.Trigger == EnqueueTrigger.Manual
            ? GateDecision.Review()
            : ReviewGate.Evaluate(pr, ctx.RunKind == RunKind.ReviewDraft ? null : ctx.Fetch.PriorRun,
                ctx.Fetch.Threads, _Clock.GetUtcNow(),
                forceReview: ctx.ForceReview && ctx.RunKind == RunKind.Review && ctx.Trigger == EnqueueTrigger.Manual);
        logger?.LogDebug("gate decision for {Pr}: shouldReview={ShouldReview}, reason={Reason}, hasPriorRun={HasPriorRun}, threadCount={ThreadCount}",
            ctx.Pr, ctx.Gate.ShouldReview, ctx.Gate.Reason, ctx.Fetch.PriorRun is not null, ctx.Fetch.Threads.Count);
        if (!ctx.Gate.ShouldReview)
        {
            ctx.Terminate(ctx.Gate.Reason);
        }

        return Task.CompletedTask;
    }
}
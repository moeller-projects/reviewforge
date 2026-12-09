using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 10 (finalize): mark the in-flight run completed. Upserts the shell persisted by
/// <see cref="BeginRunStage"/> — sets Success/completion and merges finding rows with their
/// posted thread ids. Carried-forward prior findings are included so the known-key
/// set never decays to accepted-only. Skipped runs (gate-terminated) never reach here.
/// </summary>
public sealed class PersistRunStage(
    IFindingStore store,
    TimeProvider? clock = null,
    ILogger<PersistRunStage>? logger = null) : IReviewStage
{
    private readonly ILogger<PersistRunStage>? _Logger = logger;
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    public string Name => "persist-run";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        // Checked for symmetry with stages 8/9: a cancel requested before the finalize
        // write must not persist a run the publish stages never ran.
        ct.ThrowIfCancellationRequested();

        var findings = AppliedFixPersistence.BuildFinalRows(
            ctx, key => ctx.Published.PostedThreadIds.TryGetValue(key, out var id) ? id : null);

        // Watermark for the follow-up gate: the newest comment timestamp observed at
        // stage-1 fetch, in ADO server time. Comments the run itself posts (stage 9) are
        // not in ctx.Fetch.Threads, so they cannot raise the watermark of their own run.
        var lastObservedComment = ctx.Fetch.Threads
            .SelectMany(t => t.Comments)
            .Where(c => c.IsHuman)
            .Select(c => (DateTimeOffset?) c.PublishedAt)
            .Max();

        var run = new ReviewRun(
            ctx.RunId,
            ctx.Pr,
            ctx.RequirePullRequest().SourceCommitSha,
            ctx.Classification.Kind,
            ctx.FixContinuation?.Selection.SourceReview?.Run.StartedAt ?? ctx.StartedAt,
            _Clock.GetUtcNow(),
            Success: true,
            findings,
            LastObservedCommentAt: ctx.FixCommentWatermark ?? ctx.FixContinuation?.Selection.SourceReview?.Run.LastObservedCommentAt ?? lastObservedComment,
            Pipeline: ctx.RunKind.ToString(),
            FindingObservations: ctx.ResumeFixContinuation
                ? ctx.FixContinuation?.Selection.SourceReview?.Run.FindingObservations : ctx.SnapshotFindingObservations(),
            Diagnostics: ctx.ResumeFixContinuation
                ? ctx.FixContinuation?.Selection.SourceReview?.Run.Diagnostics : ctx.SnapshotDiagnostics());

        _Logger?.LogDebug(
            "persist-run: saving completed run with {FindingCount} finding rows, {PostedThreadCount} posted thread ids, observed human-comment watermark {LastObservedCommentAt}",
            findings.Count, ctx.Published.PostedThreadIds.Count, lastObservedComment);
        if (ctx.FixContinuation is not null) PublishGuardChecks.ThrowIfClaimLost(ctx, "before source review persistence");
        await store.SaveRunAsync(run, ct).ConfigureAwait(false);
        if (ctx.FixContinuation is not null && store is IFixContinuationStore checkpoints)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after source review persistence");
            var checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
            ctx.FixContinuation = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision,
                checkpoint.Selection.Items[0].Key, checkpoint.Progress[0] with { SourceReviewPersisted = true }, ct).ConfigureAwait(false);
        }
    }
}
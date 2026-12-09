using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 9 (between validate and triage): persist the in-flight run shell — run row with
/// Success=false, CompletedAt=null, plus one finding row per known key (accepted this run
/// plus carried-forward prior findings, ThreadId=null). Every later external write can now
/// backfill against a durable row, and an interrupted run is visible as in-flight instead of
/// vanishing. GetLastCompletedRunAsync filters on CompletedAt != null && Success, so the
/// shell never seeds the next run's gate or dedupe.
/// </summary>
public sealed class BeginRunStage(IFindingStore store, ILogger<BeginRunStage>? logger = null) : IReviewStage
{
    public string Name => "begin-run";

    public Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        // Rows: accepted findings (with deterministic-fix JSON) + carry-forward prior
        // identities. Commanded-fix audit rows are added by the finalize stage, once the
        // suggestion thread ids exist.
        if (ctx.ResumeFixContinuation && ctx.FixContinuation?.Selection.SourceReview is { } frozen)
            return store.SaveRunAsync(frozen.Run, ct);
        var findings = AppliedFixPersistence.BuildRows(ctx);
        logger?.LogDebug("beginning persisted run shell for {Pr}: findingRows={FindingCount}, kind={Kind}",
            ctx.Pr, findings.Count, ctx.Classification.Kind);

        var run = new ReviewRun(
            ctx.RunId, ctx.Pr, ctx.RequirePullRequest().SourceCommitSha, ctx.Classification.Kind,
            ctx.StartedAt, CompletedAt: null, Success: false, findings,
            Pipeline: ctx.RunKind.ToString(),
            FindingObservations: ctx.SnapshotFindingObservations(),
            Diagnostics: ctx.SnapshotDiagnostics());

        return store.SaveRunAsync(run, ct);
    }
}
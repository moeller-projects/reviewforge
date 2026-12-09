using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Post-gate shell only. A retry never replaces durable source data or completion.</summary>
public sealed class BeginRunStage(IFindingStore store, ILogger<BeginRunStage>? logger = null) : IReviewStage
{
    public string Name => "begin-run";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frozen = ctx.ResumeFixContinuation ? ctx.FixContinuation?.Selection.SourceReview?.Run : null;
        var existing = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (existing.Pr != ctx.Pr || existing.HeadSha != ctx.RequirePullRequest().SourceCommitSha
                || existing.Pipeline != ctx.RunKind.ToString() || frozen is not null && existing.StartedAt != frozen.StartedAt)
                throw new InvalidOperationException("Persisted source identity conflicts with the request.");
            ctx.StartedAt = existing.StartedAt;
            return;
        }
        // Legacy checkpoints may outlive their shell; their frozen payload is the recovery authority.
        var shell = frozen ?? new ReviewRun(ctx.RunId, ctx.Pr, ctx.RequirePullRequest().SourceCommitSha,
            ctx.Classification.Kind, ctx.StartedAt, null, false, [], Pipeline: ctx.RunKind.ToString(),
            Diagnostics: ctx.SnapshotDiagnostics());
        ctx.StartedAt = shell.StartedAt;
        logger?.LogDebug("beginning persisted run shell {RunId} for {Pr}", ctx.RunId, ctx.Pr);
        await store.SaveRunAsync(shell, ct).ConfigureAwait(false);
    }
}

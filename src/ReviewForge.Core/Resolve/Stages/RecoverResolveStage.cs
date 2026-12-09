using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Resolve.Stages;

/// <summary>Reconcile durable outcomes before any new triage or editing, including recovery-only requests.</summary>
public sealed class RecoverResolveStage(IPullRequestSource source, IFindingStore store, IGitOps git,
    bool setFixedStatus, string? pat = null) : IReviewStage
{
    public string Name => "recover-resolve";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var actions = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        var canonical = await store.GetPushedFixesAsync(ctx.Pr, ctx.RunId, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve recovery read");
        if (actions.All(action => action.ReplyPosted) && canonical.Count == 0) return;
        await new ReplyCommentsStage(source, store, setFixedStatus, git: git, pat: pat).ExecuteAsync(ctx, ct).ConfigureAwait(false);
        actions = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        canonical = await store.GetPushedFixesAsync(ctx.Pr, ctx.RunId, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve recovery");
        if (actions.Any(action => !action.ReplyPosted) || canonical.Any(row => !row.ReplyPosted))
            throw new InvalidOperationException("Resolve recovery pending: awaiting authoritative push or reply evidence; no new work performed.");
        // Do not reinterpret the same comments as new work in a recovery request.
        ctx.Terminate("Resolve outcomes reconciled; no new work performed");
    }
}

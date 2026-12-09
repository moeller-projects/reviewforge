using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Bind the source publication receipt to its exact frozen current-bot target before source completion.</summary>
public sealed class BindReviewFixTargetsStage(IPullRequestSource source, IFindingStore store) : IReviewStage
{
    public string Name => "bind-review-fix-targets";
    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        if (ctx.FixContinuation is null) return;
        var checkpoints = (IFixContinuationStore)store;
        var checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
        var run = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source publication ledger.");
        var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        foreach (var item in checkpoint.Selection.Items)
        {
            var index = checkpoint.Selection.Items.IndexOf(item);
            if (checkpoint.Progress[index].IsTerminal || checkpoint.Progress[index].ThreadId is not null) continue;
            int id;
            if (item.Command is { } command)
            {
                id = command.ThreadId;
                if (!threads.Any(t => t.Id == id && t.Anchor == command.Anchor))
                    throw new InvalidOperationException("Exact stored command target/anchor is no longer observable.");
            }
            else
            {
                var receipt = run.Findings.Single(f => f.DedupeKey == item.Key);
                var progress = checkpoint.Progress[index];
                if (receipt.PublicationRetiredReason is { } reason && !receipt.Published && !receipt.PublicationAttempted
                    && receipt.PublicationIntent?.Target == item.SourceTarget && item.SourceTarget is not null
                    && !(run.FindingObservations?.Any(o => o.DedupeKey == item.Key && o.PublicationAttempted) ?? false)
                    && progress.Status == FixContinuationStatus.Selected && progress.Publication is null && progress.CommitSha is null)
                {
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "before retiring untouched fix selection");
                    checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, item.Key,
                        progress with { Status = FixContinuationStatus.Skipped, Outcome = "source publication retired: " + reason }, ct).ConfigureAwait(false);
                    continue;
                }
                if (!receipt.Published || receipt.ThreadId is not { } targetId)
                    throw new InvalidOperationException("Source finding has no confirmed publication receipt.");
                id = targetId;
                var target = threads.SingleOrDefault(t => t.Id == id);
                if (target is null || item.SourceTarget is null || !item.SourceTarget.Matches(target, item.Key, user))
                    throw new InvalidOperationException("Source target lacks exact current-bot body/anchor/key proof.");
            }
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before durable target binding");
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, item.Key,
                checkpoint.Progress[index] with { ThreadId = id }, ct).ConfigureAwait(false);
        }
        ctx.FixContinuation = checkpoint;
    }
}

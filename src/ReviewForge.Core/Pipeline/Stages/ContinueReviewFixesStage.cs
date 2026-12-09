using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Same-execution continuation; never collects resolve candidates or invokes resolve verification.</summary>
public sealed class ContinueReviewFixesStage(IPullRequestSource source, IFindingStore store,
    RepoCheckoutPool pool, IGitOps? git, NativeReviewAgent agent, string? pat) : IReviewStage
{
    public string Name => "continue-review-fixes";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        if (ctx.FixContinuation is null) return;
        var checkpoints = store as IFixContinuationStore
            ?? throw new InvalidOperationException("Missing fix continuation store.");
        var checkpoint = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing selected fix continuation.");
        var envelope = checkpoint.Selection.SourcePublicationRunId is null ? null
            : await store.GetSourcePublicationAsync(ctx.RunId, ct).ConfigureAwait(false);
        checkpoint.Selection.ValidateSourceReference(envelope);
        var sourceSuperseded = envelope?.Progress.SourceSuperseded ?? checkpoint.Progress[0].SourceSuperseded;
        var persisted = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false);
        if (persisted?.CompletedAt is null || envelope is { IsComplete: false } || (!persisted.Success && !sourceSuperseded))
            throw new InvalidOperationException("Source review must persist before bounded fixes.");
        var guard = ctx.PublishGuard ?? throw new InvalidOperationException("Continuation requires the original worker guard.");
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before continuation");
        if (envelope is null && !checkpoint.Progress[0].SourceReviewPersisted)
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, checkpoint.Selection.Items[0].Key,
                checkpoint.Progress[0] with { SourceReviewPersisted = true }, ct).ConfigureAwait(false);
        if (sourceSuperseded)
            checkpoint = await FixSelectionAbandonment.MarkAsync(store, checkpoint, guard, sourceSuperseded: true, ct).ConfigureAwait(false);
        if (checkpoint.IsComplete) { ctx.FixContinuation = checkpoint; return; }
        if (checkpoint.Progress.All(p => p.IsTerminal))
        {
            await DeliverPlainAsync(ctx, checkpoints, guard, ct).ConfigureAwait(false);
            ctx.FixContinuation = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false);
            return;
        }
        var gitOps = git ?? throw new InvalidOperationException("Fix continuation requires git operations.");
        var boundary = new FixCheckpointBoundary(checkpoints, source, gitOps, agent, ctx.Reasoning.ContextStore);
        var pullRequest = envelope?.Snapshot.PullRequest ?? checkpoint.Selection.SourceReview?.PullRequest
            ?? throw new InvalidOperationException("Missing source publication context.");
        if (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion
            && checkpoint.Progress.Any(p => p.Status == FixContinuationStatus.PublicationReady))
        {
            // Reconcile durable/attempted output before touching any still-fresh candidate.
            await boundary.PublishSuggestionsAsync(ctx.Pr, ctx.RunId, guard, ct).ConfigureAwait(false);
            checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
            if (checkpoint.Progress.All(p => p.IsTerminal))
            {
                await DeliverPlainAsync(ctx, checkpoints, guard, ct).ConfigureAwait(false);
                ctx.FixContinuation = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false);
                return;
            }
        }
        // Reconciled suggestions keep their bindings; only untouched candidates may be superseded.
        var fresh = checkpoint.Progress.All(p => p.Status is FixContinuationStatus.Selected
            or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.Skipped or FixContinuationStatus.Failed
            || (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion && p.Status == FixContinuationStatus.Completed));
        if (fresh)
        {
            var current = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before fresh continuation head check");
            if (current.Id != ctx.Pr.PrId) throw new InvalidOperationException("PR identity changed.");
            if (!string.Equals(current.SourceCommitSha, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase))
            {
                checkpoint = await FixSelectionAbandonment.MarkAsync(store, checkpoint, guard, sourceSuperseded: false, ct).ConfigureAwait(false);
                await DeliverPlainAsync(ctx, checkpoints, guard, ct).ConfigureAwait(false);
                ctx.FixContinuation = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false);
                return;
            }
        }
        // Source checkout is read-only and can be released before the private writable lease.
        ctx.Repository.Dispose();
        ctx.RepoLease?.Dispose();
        ctx.RepoLease = null;
        using var checkout = await pool.AcquirePrivateAsync(ctx.RunId, ctx.Pr.RepositoryId,
            pullRequest.CloneUrl, pullRequest.TargetCommitSha, checkpoint.Selection.HeadSha, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after private checkout");
        var started = checkpoint.Progress.Any(p => p.Status is not (FixContinuationStatus.Selected
            or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.Skipped or FixContinuationStatus.Failed));
        if (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead && started)
            await boundary.RecoverCommitsAsync(ctx.Pr, ctx.RunId, checkout, guard, ct, pat).ConfigureAwait(false);
        else
        {
            if (checkpoint.Progress.Any(p => !p.IsTerminal && p.ThreadId is null))
                throw new InvalidOperationException("Source publication must durably bind every selected target before persistence.");
            var prepared = await boundary.PrepareAsync(ctx.Pr, ctx.RunId, checkout, guard, ct).ConfigureAwait(false);
            if (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead && prepared.Count > 0)
                await boundary.CommitAsync(ctx.Pr, ctx.RunId, checkout, prepared, guard, ct, pat).ConfigureAwait(false);
        }
        if (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion)
            await boundary.PublishSuggestionsAsync(ctx.Pr, ctx.RunId, guard, ct).ConfigureAwait(false);
        await DeliverPlainAsync(ctx, checkpoints, guard, ct).ConfigureAwait(false);
        checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
        if (!checkpoint.IsComplete) throw new InvalidOperationException("Fix continuation still has unresolved output obligations.");
        ctx.FixContinuation = checkpoint;
    }

    private async Task DeliverPlainAsync(ReviewContext ctx, IFixContinuationStore checkpoints, Func<bool> guard, CancellationToken ct)
    {
        var checkpoint = (await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false))!;
        for (var index = 0; index < checkpoint.Progress.Length; index++)
        {
            var item = checkpoint.Selection.Items[index];
            var progress = checkpoint.Progress[index];
            if (!item.RequiresPlainDelivery || progress.Status is not (FixContinuationStatus.Skipped or FixContinuationStatus.Failed)
                || progress.PlainDelivery is { Delivered: true }) continue;
            ct.ThrowIfCancellationRequested();
            if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
            if (progress.PlainDelivery is null)
            {
                var status = progress.Outcome == "fix budget exhausted" ? "budget-exhausted"
                    : progress.Outcome == "overlapping selected fix" ? "overlapping"
                    : progress.Outcome == "incomplete" ? "incomplete"
                    : progress.Outcome == "source branch changed before fixing" ? "head-changed" : "declined";
                var text = ScribanTextTemplateRenderer.Default.Render("Comments/fix-command-status", new
                {
                    Status = status, MaxFixes = checkpoint.Selection.Policy.MaxAppliedFixes,
                    Path = item.Command!.Anchor.FilePath, item.Command.Anchor.StartLine, item.Command.Anchor.EndLine,
                });
                var body = CommentFormatter.WithBotPreamble(text)
                    + $"\n\n<!-- reviewforge-plain:{ctx.RunId:N}:{item.Command.ThreadId}:{item.SourceCommentAt!.Value.UtcTicks} -->";
                checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, item.Key,
                    progress with { PlainDelivery = new(body, item.Command.ThreadId, item.SourceCommentAt.Value) }, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[index];
            }
            var intent = progress.PlainDelivery!;
            var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
            var thread = threads.SingleOrDefault(t => t.Id == intent.ThreadId && t.Anchor == item.Command!.Anchor)
                ?? throw new InvalidOperationException("Plain-output command target changed.");
            var observed = thread.Comments.Any(c => c.IsBot && c.AuthorId == user.Id && c.Text == intent.Body);
            if (!observed)
            {
                if (intent.Attempted) throw new InvalidOperationException("Plain reply attempt is unobserved; reconciliation pending.");
                checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, item.Key,
                    progress with { PlainDelivery = intent with { Attempted = true } }, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[index];
                if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
                await source.ReplyToThreadAsync(ctx.Pr, intent.ThreadId, intent.Body, ct).ConfigureAwait(false);
                if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
            }
            if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(ctx.RunId, checkpoint.Revision, item.Key,
                progress with { PlainDelivery = intent with { Attempted = true, Delivered = true } }, ct).ConfigureAwait(false);
        }
    }
}

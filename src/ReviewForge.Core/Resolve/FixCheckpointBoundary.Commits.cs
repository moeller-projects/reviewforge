using ReviewForge.Core.Comments;
using ReviewForge.Core.Commits;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.Resolve;

public sealed partial class FixCheckpointBoundary
{
    private IFindingStore Findings => store as IFindingStore
        ?? throw new InvalidOperationException("Commit checkpoints require the canonical finding store on the same effective store.");

    /// <summary>Consumes only this boundary's unchanged prepared batch. Never applies ordinary
    /// Resolve enablement, commands or verification to the frozen AutoFix policy.</summary>
    public async Task CommitAsync(PrKey pr, Guid runId, RepoCheckout checkout,
        IReadOnlyList<PreparedCheckpointFix> prepared, Func<bool> guard, CancellationToken ct, string? pat = null)
    {
        var originalGuard = guard;
        guard = () => originalGuard() && !checkout.IsDisposed;
        var checkpoint = await LoadAsync(pr, runId, guard, ct).ConfigureAwait(false);
        RequireCommitCheckout(checkpoint, checkout);
        ValidateReservedRanges(checkpoint);
        await PreflightAsync(pr, checkpoint, checkout, guard, ct).ConfigureAwait(false);
        var selected = checkpoint.Selection.Items.Where((_, i) => checkpoint.Progress[i].Status == FixContinuationStatus.Selected).ToArray();
        if (prepared.Count == 0 || prepared.Count != selected.Length || prepared.Select(f => f.Key).Distinct().Count() != prepared.Count
            || checkpoint.Progress.Any(p => p.Status is not (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.Skipped or FixContinuationStatus.Failed)))
            throw new InvalidOperationException("Prepared batch differs from selected outstanding work; recover existing intent instead.");
        foreach (var fix in prepared)
        {
            var item = selected.SingleOrDefault(item => item.Key == fix.Key);
            var receipt = fix.Receipt;
            if (item is null || receipt is null || receipt.RunId != runId || receipt.Pr != pr
                || !ReferenceEquals(receipt.Checkout, checkout) || receipt.Key != fix.Key || receipt.Change != fix.Change
                || !ReferenceEquals(receipt.Editor, fix.Editor) || PathOf(item) != fix.Change.FilePath
                || receipt.Fingerprint != fix.Editor.Fingerprint(fix.Change.FilePath))
                throw new InvalidOperationException("Prepared edit identity, path, checkout or bytes changed.");
        }
        var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        Check(guard, ct);
        foreach (var item in selected)
            ValidateTarget(item, checkpoint.Progress[Index(checkpoint, item.Key)].ThreadId
                ?? throw new InvalidOperationException("Missing commit target."), threads, user);
        var policy = checkpoint.Selection.Policy;
        var ordered = prepared.OrderBy(f => f.Change.FilePath, RepoPath.PathComparer).ToArray();
        var groups = policy.CommitGranularity == AutoFixCommitGranularity.Single ? [ordered]
            : ordered.GroupBy(f => f.Change.FilePath, RepoPath.PathComparer).Select(group => group.ToArray()).ToArray();
        var localHead = checkpoint.Selection.HeadSha;
        var rows = new List<PushedFix>();
        foreach (var group in groups)
        {
            await HostPreflightAsync(pr, checkpoint.Selection.HeadSha, guard, ct).ConfigureAwait(false);
            await CheckLocalProgressAsync(checkout, localHead, guard, ct).ConfigureAwait(false);
            var message = ConventionalCommitBuilder.Build(runId, group.Select(fix =>
            {
                var item = selected.Single(item => item.Key == fix.Key);
                var change = fix.Change;
                var proposal = new FixProposal(change.FilePath, change.StartLine, change.EndLine, change.Replacement,
                    item.Proposal?.Rationale ?? "Requested bounded fix", item.Origin, item.Command?.ThreadId);
                return new ConventionalCommitBuilder.CommitFixInput(new AppliedFix(item.Key, proposal), null);
            }).ToArray());
            foreach (var fix in group)
            {
                var progress = checkpoint.Progress[Index(checkpoint, fix.Key)];
                checkpoint = await AdvanceAsync(checkpoint, fix.Key, progress with
                    { Status = FixContinuationStatus.CommitPreparing }, guard, ct).ConfigureAwait(false);
            }
            await HostPreflightAsync(pr, checkpoint.Selection.HeadSha, guard, ct).ConfigureAwait(false);
            await CheckLocalProgressAsync(checkout, localHead, guard, ct).ConfigureAwait(false);
            Check(guard, ct);
            foreach (var fix in group)
                if (fix.Receipt!.Fingerprint != fix.Editor.Fingerprint(fix.Change.FilePath))
                    throw new InvalidOperationException("Prepared file bytes changed during commit preflight.");
            localHead = await git.CommitAsync(checkout.Path, message, policy.CommitAuthorName!, policy.CommitAuthorEmail!,
                group.Select(fix => fix.Change.FilePath).Distinct(RepoPath.PathComparer).ToArray(), ct).ConfigureAwait(false);
            Check(guard, ct);
            var subject = ConventionalCommitBuilder.SubjectOf(message);
            foreach (var fix in group)
            {
                var index = Index(checkpoint, fix.Key);
                var item = checkpoint.Selection.Items[index];
                var previous = checkpoint.Progress[index];
                var body = FixCommentFormatter.FormatCommittedFixReply(localHead, subject, item.Origin == FixOrigin.LlmCommanded)
                    + "\n\n" + Marker(checkpoint.Selection, item.Key);
                checkpoint = await AdvanceAsync(checkpoint, fix.Key, previous with
                {
                    Status = FixContinuationStatus.PublicationReady, CommitSha = localHead,
                    Publication = new(body, new(fix.Change.FilePath, fix.Change.StartLine, fix.Change.EndLine), item.Key)
                }, guard, ct).ConfigureAwait(false);
                rows.Add(new(0, runId, "checkpoint:" + item.Key, localHead, subject, previous.ThreadId,
                    false, item.Origin == FixOrigin.LlmCommanded, false, default));
            }
        }
        checkpoint = await FinalizeBudgetDeferralsAsync(checkpoint, guard, ct).ConfigureAwait(false);
        var push = new GuardedPush(git, Findings, pat);
        await push.SaveIntentAsync(pr, runId, rows, guard, ct).ConfigureAwait(false);
        for (var i = 0; i < checkpoint.Progress.Length; i++)
        {
            var progress = checkpoint.Progress[i];
            if (progress.Status == FixContinuationStatus.PublicationReady)
                checkpoint = await AdvanceAsync(checkpoint, checkpoint.Selection.Items[i].Key,
                    progress with { Status = FixContinuationStatus.PushPending }, guard, ct).ConfigureAwait(false);
        }
        var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        var branch = Branch(current);
        await CheckLocalProgressAsync(checkout, localHead, guard, ct).ConfigureAwait(false);
        try
        {
            if (current.Id != pr.PrId || current.IsDraft) throw new InvalidOperationException("Selected PR is not writable.");
            if (!string.Equals(current.SourceCommitSha, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase))
                throw new PrHeadChangedException(checkpoint.Selection.HeadSha, current.SourceCommitSha);
            await push.PushAsync(pr, runId, checkout.Path, current.CloneUrl, branch, checkpoint.Selection.HeadSha,
                guard, ct, localHead).ConfigureAwait(false);
        }
        catch (PrHeadChangedException error) when (string.Equals(error.Expected, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(error.Actual, error.Expected, StringComparison.OrdinalIgnoreCase))
        {
            // Only a definitive refusal from this attempt may introduce rejection evidence.
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                foreach (var item in checkpoint.Selection.Items)
                {
                    var progress = checkpoint.Progress[Index(checkpoint, item.Key)];
                    if (progress.Status != FixContinuationStatus.PushPending) continue;
                    var body = $"{FixCommentFormatter.BotPreamble}\n\nFix not pushed: source branch changed.\n\n{Marker(checkpoint.Selection, item.Key)}";
                    checkpoint = await store.AdvanceFixContinuationAsync(runId, checkpoint.Revision, item.Key,
                        progress with { Status = FixContinuationStatus.PushRejected,
                            Rejection = new(checkpoint.Selection.HeadSha, error.Actual, body) }, audit.Token).ConfigureAwait(false);
                }
                await Findings.AbandonPushedFixesAsync(pr, runId, audit.Token).ConfigureAwait(false);
            }
            catch (Exception persistenceError) { error.Data["RejectionPersistenceFailure"] = persistenceError; }
            throw;
        }
        await RecoverCommitsAsync(pr, runId, checkout, guard, ct, pat).ConfigureAwait(false);
    }

    /// <summary>Restart consumer: no preparation, editor, agent, commit or push. Unknown outcomes
    /// remain pending. A descendant tip is sufficient only when every canonical commit is reachable.</summary>
    public async Task RecoverCommitsAsync(PrKey pr, Guid runId, RepoCheckout checkout,
        Func<bool> guard, CancellationToken ct, string? pat = null)
    {
        var originalGuard = guard;
        guard = () => originalGuard() && !checkout.IsDisposed;
        Check(guard, ct);
        var checkpoint = await store.GetFixContinuationAsync(runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing checkpoint.");
        Check(guard, ct);
        checkpoint.Validate();
        if (checkpoint.Selection.Pr != pr || checkpoint.Selection.RunId != runId) throw new InvalidOperationException("Checkpoint binding mismatch.");
        RequireCommitCheckout(checkpoint, checkout);
        var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (current.Id != pr.PrId || current.IsDraft) throw new InvalidOperationException("PR is not writable.");
        var rows = await Findings.GetPushedFixesAsync(pr, runId, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (rows.Count == 0)
            checkpoint = await FinalizeBudgetDeferralsAsync(checkpoint, guard, ct).ConfigureAwait(false);
        if (rows.Count == 0 && checkpoint.Progress.Any(progress => progress.Status == FixContinuationStatus.CommitPreparing
            || progress.NotAttempted is not null
            || (progress.Status == FixContinuationStatus.PublicationReady && !string.IsNullOrWhiteSpace(progress.CommitSha))))
        {
            // Push starts only after the atomic canonical batch and every PushPending write.
            // Missing ancestry after that boundary is NEVER evidence of a non-attempt.
            if (checkpoint.Progress.Any(progress => progress.Status is
                FixContinuationStatus.PushPending or FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected
                || progress.Rejection is not null || (progress.Status == FixContinuationStatus.Completed && progress.NotAttempted is null)))
                throw new InvalidOperationException("Missing canonical intent after push boundary; awaiting authoritative reconciliation.");
            foreach (var item in checkpoint.Selection.Items)
            {
                var progress = checkpoint.Progress[Index(checkpoint, item.Key)];
                if (progress.Status is not (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.CommitPreparing or FixContinuationStatus.PublicationReady)) continue;
                var body = $"{FixCommentFormatter.BotPreamble}\n\nFix push not attempted: local preparation was interrupted before canonical push intent.\n\n{Marker(checkpoint.Selection, item.Key)}";
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                {
                    Status = FixContinuationStatus.PushNotAttempted, Outcome = null, NotAttempted = new(body)
                }, guard, ct).ConfigureAwait(false);
            }
        }
        if (rows.Select(row => row.DedupeKey).Distinct(StringComparer.Ordinal).Count() != rows.Count
            || (rows.Count != 0 && checkpoint.Progress.Count(progress => progress.CommitSha is not null) != rows.Count))
            throw new InvalidOperationException("Canonical batch is incomplete; awaiting authoritative reconciliation.");
        foreach (var row in rows)
        {
            var key = row.DedupeKey.StartsWith("checkpoint:", StringComparison.Ordinal) ? row.DedupeKey[11..] : string.Empty;
            var index = Index(checkpoint, key);
            var progress = checkpoint.Progress[index];
            if (progress.CommitSha != row.CommitSha || progress.ThreadId != row.ThreadId || progress.Publication is null)
                throw new InvalidOperationException("Canonical intent conflicts with checkpoint.");
            if (progress.Status == FixContinuationStatus.PublicationReady)
                checkpoint = await AdvanceAsync(checkpoint, key, progress with { Status = FixContinuationStatus.PushPending }, guard, ct).ConfigureAwait(false);
        }
        checkpoint = await FinalizeBudgetDeferralsAsync(checkpoint, guard, ct).ConfigureAwait(false);
        var rejection = checkpoint.Progress.FirstOrDefault(progress => progress.Rejection is not null)?.Rejection;
        if (rejection is not null)
        {
            foreach (var item in checkpoint.Selection.Items)
            {
                var progress = checkpoint.Progress[Index(checkpoint, item.Key)];
                if (progress.Status != FixContinuationStatus.PushPending) continue;
                var body = $"{FixCommentFormatter.BotPreamble}\n\nFix not pushed: source branch changed.\n\n{Marker(checkpoint.Selection, item.Key)}";
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                    { Status = FixContinuationStatus.PushRejected, Rejection = rejection with { ReplyBody = body } }, guard, ct).ConfigureAwait(false);
            }
            await Findings.AbandonPushedFixesAsync(pr, runId, ct).ConfigureAwait(false);
            Check(guard, ct);
        }
        var confirmed = rejection is null && rows.Count != 0 && await new GuardedPush(git, Findings, pat).ConfirmReachableAsync(pr, runId,
            checkout.Path, current.CloneUrl, Branch(current), guard, ct).ConfigureAwait(false);
        for (var i = 0; i < checkpoint.Progress.Length; i++)
        {
            var progress = checkpoint.Progress[i];
            var item = checkpoint.Selection.Items[i];
            if (progress.Status == FixContinuationStatus.PushPending && confirmed)
            {
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with { Status = FixContinuationStatus.Pushed }, guard, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[i];
            }
            if (progress.Status is not (FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected or FixContinuationStatus.PushNotAttempted)) continue;
            var row = rows.SingleOrDefault(row => row.DedupeKey == "checkpoint:" + item.Key);
            if (progress.Status == FixContinuationStatus.Pushed && (row is null || !confirmed))
                throw new InvalidOperationException("Pushed checkpoint lacks canonical confirmation.");
            if (progress.Status == FixContinuationStatus.Pushed && row!.ReplyPosted)
            {
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                    { Status = FixContinuationStatus.Completed, Outcome = "canonical reply confirmation recovered" }, guard, ct).ConfigureAwait(false);
                continue;
            }
            var body = progress.NotAttempted?.ReplyBody ?? progress.Rejection?.ReplyBody ?? progress.Publication!.Body;
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            Check(guard, ct);
            var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
            Check(guard, ct);
            var target = progress.ThreadId ?? throw new InvalidOperationException("Missing target.");
            ValidateTarget(item, target, threads, user);
            if (!threads.Single(t => t.Id == target).Comments.Any(comment => Safe(comment, user, body)))
            {
                if (progress.Outcome == "commit-reply-attempted") throw new InvalidOperationException("Commit reply outcome unknown; awaiting host evidence.");
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with { Outcome = "commit-reply-attempted" }, guard, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[i];
                await HostPreflightAsync(pr, current.SourceCommitSha, guard, ct).ConfigureAwait(false);
                await source.ReplyToThreadAsync(pr, target, body, ct).ConfigureAwait(false);
                Check(guard, ct);
            }
            if (progress.Status == FixContinuationStatus.Pushed)
                await Findings.MarkPushedFixRepliedAsync(row!.Id, ct).ConfigureAwait(false);
            checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                { Status = FixContinuationStatus.Completed, Outcome = "commit outcome reply confirmed" }, guard, ct).ConfigureAwait(false);
        }
    }

    private async Task<FixContinuation> FinalizeBudgetDeferralsAsync(FixContinuation checkpoint,
        Func<bool> guard, CancellationToken ct)
    {
        // Only durable publication intents, never rollbackable private bytes, establish exhaustion.
        if (checkpoint.Progress.Count(progress => progress.Publication is not null) < checkpoint.Selection.Policy.MaxAppliedFixes)
            return checkpoint;
        for (var i = 0; i < checkpoint.Progress.Length; i++)
        {
            var progress = checkpoint.Progress[i];
            if (progress.Status == FixContinuationStatus.BudgetDeferred)
                checkpoint = await AdvanceAsync(checkpoint, checkpoint.Selection.Items[i].Key,
                    progress with { Status = FixContinuationStatus.Skipped }, guard, ct).ConfigureAwait(false);
        }
        return checkpoint;
    }

    private static void RequireCommitCheckout(FixContinuation checkpoint, RepoCheckout checkout)
    {
        if (checkpoint.Selection.Policy.PublishMode != AutoFixPublishMode.CommitOnHead || !checkout.IsPrivate || checkout.IsDisposed
            || checkout.PrivateRunId != checkpoint.Selection.RunId || checkout.RepositoryId != checkpoint.Selection.Pr?.RepositoryId)
            throw new InvalidOperationException("Commit requires selected commit mode and this run's live private checkout.");
    }

    private async Task CheckLocalProgressAsync(RepoCheckout checkout, string expected, Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        var actual = await git.GetHeadShaAsync(checkout.Path, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (checkout.IsDisposed || !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Private checkout drifted from this run's own local progress.");
    }

    private static string Branch(PullRequest pr) => pr.SourceRefName is { } reference
        && reference.StartsWith("refs/heads/", StringComparison.Ordinal) && reference.Length > 11
            ? reference[11..] : throw new InvalidOperationException("Missing source branch.");
}

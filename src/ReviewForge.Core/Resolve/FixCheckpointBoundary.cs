using System.Security.Cryptography;
using System.Text;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Comments;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.Resolve;

/// <summary>Accepted detached edit and rollback handle for the later guarded commit consumer.
/// Suggestion bytes have already been restored. Commit bytes remain only after a completed pass.</summary>
public sealed record PreparedCheckpointFix(string Key, FixFileChange Change, HashLineEditor Editor)
{
    internal PreparedFixReceipt? Receipt { get; init; }
}

internal sealed record PreparedFixReceipt(Guid RunId, PrKey Pr, RepoCheckout Checkout, string Key,
    FixFileChange Change, HashLineEditor Editor, string Fingerprint);

/// <summary>Exact checkpoint preparation and durable suggestion output, independent of ordinary
/// resolve collection/configuration. Eligibility and the shared budget are frozen by the selector.
/// The original worker must supply its live claim AND queue-lease guard on every call.</summary>
public sealed partial class FixCheckpointBoundary(IFixContinuationStore store, IPullRequestSource source,
    IGitOps git, NativeReviewAgent agent, ContextStore contextStore)
{
    private const string SuggestionAttempted = "suggestion-attempted";
    private const string ReplyAttempted = "suggestion-reply-attempted";

    public async Task BindTargetAsync(PrKey pr, Guid runId, string key, int threadId,
        Func<bool> guard, CancellationToken ct)
    {
        var checkpoint = await LoadAsync(pr, runId, guard, ct).ConfigureAwait(false);
        var index = Index(checkpoint, key);
        var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        Check(guard, ct);
        ValidateTarget(checkpoint.Selection.Items[index], threadId, threads, user);
        var previous = checkpoint.Progress[index];
        if (previous.ThreadId == threadId) return;
        await store.AdvanceFixContinuationAsync(runId, checkpoint.Revision, key,
            previous with { ThreadId = threadId }, ct).ConfigureAwait(false);
        Check(guard, ct);
    }

    /// <summary>Uses only selected proposals/commands, never PR-wide candidates or MaxThreads.
    /// A failed batch rolls retained edits back in reverse order. Caller owns accepted commit edits.</summary>
    public async Task<IReadOnlyList<PreparedCheckpointFix>> PrepareAsync(PrKey pr, Guid runId,
        RepoCheckout checkout, Func<bool> guard, CancellationToken ct)
    {
        var checkpoint = await LoadAsync(pr, runId, guard, ct).ConfigureAwait(false);
        ValidateReservedRanges(checkpoint);
        if (checkout.HasPreparedCheckpointEdits
            || (checkpoint.Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead
                && checkpoint.Progress.Any(progress => progress.Status is not
                    (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.Skipped or FixContinuationStatus.Failed))))
            throw new InvalidOperationException("Commit preparation is already retained or durable; commit or reconcile before new edits.");
        if (!checkout.IsPrivate || checkout.IsDisposed || checkout.PrivateRunId != runId || checkout.RepositoryId != pr.RepositoryId)
            throw new InvalidOperationException("Fix preparation requires this run's live private repository checkout.");
        await CheckCheckoutAsync(checkpoint, checkout, guard, ct).ConfigureAwait(false);
        var manifest = await source.GetChangedFilesAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        var writable = manifest.Where(f => f.ChangeType != ChangedFileType.Delete)
            .Select(f => RepoPath.Normalize(f.Path)).ToHashSet(RepoPath.PathComparer);
        var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
        Check(guard, ct);
        var accepted = new List<PreparedCheckpointFix>();
        var originals = new Dictionary<string, string[]>(RepoPath.PathComparer);
        var mode = checkpoint.Selection.Policy.PublishMode;
        // Count durable suggestion intents once, including completed output; new accepted work spends the same budget.
        var applied = checkpoint.Progress.Count(progress => progress.Publication is not null);
        try
        {
            // Materialization hashes refer to the pinned original, not another item's edited range.
            foreach (var item in checkpoint.Selection.Items)
            {
                var path = PathOf(item);
                if (!writable.Contains(path)) throw new InvalidOperationException("Selected file is outside the PR writable manifest.");
                var reader = new HashLineEditor(new RepoPathGuard(checkout.Path), new HashSet<string>(RepoPath.PathComparer) { path });
                originals.TryAdd(path, reader.ReadAllLines(path));
            }
            foreach (var item in checkpoint.Selection.Items.OrderBy(i => i.Origin == FixOrigin.Deterministic ? 0 : 1))
            {
                var index = Index(checkpoint, item.Key);
                var progress = checkpoint.Progress[index];
                if (progress.Status is not (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred)) continue;
                var target = progress.ThreadId ?? throw new InvalidOperationException("Selected fix has no durable target binding.");
                ValidateTarget(item, target, threads, user);
                if (applied >= checkpoint.Selection.Policy.MaxAppliedFixes)
                {
                    checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                    { Status = mode == AutoFixPublishMode.CommitOnHead ? FixContinuationStatus.BudgetDeferred : FixContinuationStatus.Skipped,
                        Outcome = "fix budget exhausted" }, guard, ct).ConfigureAwait(false);
                    continue;
                }
                if (progress.Status == FixContinuationStatus.BudgetDeferred)
                {
                    checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                    { Status = FixContinuationStatus.Selected, Outcome = null }, guard, ct).ConfigureAwait(false);
                    progress = checkpoint.Progress[index];
                }
                var anchor = AnchorOf(item);
                var path = PathOf(item);
                if (Conflicts(checkpoint, item.Key, anchor, accepted))
                {
                    if (item.Origin == FixOrigin.Deterministic)
                        throw new InvalidOperationException("Selected deterministic proposals overlap.");
                    checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                    { Status = FixContinuationStatus.Skipped, Outcome = "overlapping selected fix" }, guard, ct).ConfigureAwait(false);
                    continue;
                }
                var editAnchor = mode == AutoFixPublishMode.CommitOnHead
                    ? anchor with { StartLine = CurrentLine(anchor.StartLine, path, accepted), EndLine = CurrentLine(anchor.EndLine, path, accepted) }
                    : anchor;
                await PreflightAsync(pr, checkpoint, checkout, guard, ct).ConfigureAwait(false);
                var editor = new HashLineEditor(new RepoPathGuard(checkout.Path), new HashSet<string>(RepoPath.PathComparer) { path });
                if (!editor.CaptureSnapshot(path)) throw new InvalidOperationException("Selected file does not exist.");
                var acceptedEditor = editor;
                var keep = false;
                try
                {
                    FixFileChange? change;
                    var incomplete = false;
                    if (item.Proposal is { } proposal)
                    {
                        var expected = HashLine.Of(string.Join('\n', originals[path].Skip(proposal.StartLine - 1)
                            .Take(proposal.EndLine - proposal.StartLine + 1).Select(HashLine.Normalize)));
                        var result = editor.ApplyRange(path, editAnchor.StartLine, editAnchor.EndLine, proposal.Replacement, expected);
                        if (!result.Success) throw new InvalidOperationException($"Selected proposal could not materialize: {result.Error}");
                        change = new(path, proposal.StartLine, proposal.EndLine, proposal.Replacement);
                    }
                    else
                    {
                        var pass = await BoundedFixPass.RunAsync(agent,
                            FixPromptBuilder.Build(item.Command!, path, editAnchor.StartLine, editAnchor.EndLine), contextStore,
                            checkout.Path, new HashSet<string>(RepoPath.PathComparer) { path },
                            checkpoint.Selection.Policy.FixPassMaxIterations, mode, ct,
                            completionPolicy: FixPassCompletionPolicy.AllowPartialSuggestion).ConfigureAwait(false);
                        incomplete = pass.Incomplete;
                        change = pass.Changes.SingleOrDefault();
                        if (change is not null)
                        {
                            change = change with { EndLine = Math.Max(change.StartLine, change.EndLine) };
                            if (mode == AutoFixPublishMode.CommitOnHead)
                                change = change with { StartLine = OriginalLine(change.StartLine, path, accepted), EndLine = OriginalLine(change.EndLine, path, accepted) };
                        }
                        acceptedEditor = pass.Pass.Editor;
                    }
                    // The provider may await for minutes; no accepted commit edits survive lost ownership/head.
                    await PreflightAsync(pr, checkpoint, checkout, guard, ct).ConfigureAwait(false);
                    if (change is null)
                    {
                        checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                        { Status = FixContinuationStatus.Skipped, Outcome = incomplete ? "incomplete" : "declined or incomplete" }, guard, ct).ConfigureAwait(false);
                        continue;
                    }
                    if (Conflicts(checkpoint, item.Key, new(path, change.StartLine, change.EndLine), accepted))
                        throw new InvalidOperationException("Model edit overlaps an accepted selected fix.");
                    if (mode == AutoFixPublishMode.Suggestion)
                    {
                        var suggestion = new FixProposal(path, change.StartLine, change.EndLine, change.Replacement,
                            item.Proposal?.Rationale ?? "Requested bounded fix", item.Origin, item.Command?.ThreadId);
                        var intent = new FixPublicationIntent(FixCommentFormatter.FormatSuggestion(suggestion,
                            Marker(checkpoint.Selection, item.Key)), new(path, change.StartLine, change.EndLine), item.Key);
                        checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
                        { Status = FixContinuationStatus.PublicationReady, Publication = intent }, guard, ct).ConfigureAwait(false);
                    }
                    accepted.Add(new(item.Key, change, acceptedEditor));
                    applied++;
                    keep = mode == AutoFixPublishMode.CommitOnHead;
                }
                finally { if (!keep) editor.RevertFile(path); }
            }
            var prepared = accepted.Select(fix => fix with { Receipt = new(runId, pr, checkout, fix.Key,
                fix.Change, fix.Editor, fix.Editor.Fingerprint(fix.Change.FilePath)) }).ToArray();
            checkout.HasPreparedCheckpointEdits = mode == AutoFixPublishMode.CommitOnHead && accepted.Count > 0;
            return prepared;
        }
        catch
        {
            // Each snapshot includes earlier accepted changes, hence reverse restoration order.
            List<Exception>? failures = null;
            foreach (var fix in accepted.AsEnumerable().Reverse())
                try { fix.Editor.RevertFile(fix.Change.FilePath); }
                catch (Exception error) { (failures ??= []).Add(error); }
            if (failures is not null) throw new AggregateException("Checkpoint preparation rollback failed.", failures);
            throw;
        }
    }

    /// <summary>Reopens saved intents without editors/model calls. Ambiguous writes require safe
    /// current-user host evidence before proceeding; lack of evidence never triggers a blind repost.</summary>
    public async Task PublishSuggestionsAsync(PrKey pr, Guid runId, Func<bool> guard, CancellationToken ct)
    {
        var checkpoint = await LoadAsync(pr, runId, guard, ct, allowHeadMovement: true).ConfigureAwait(false);
        if (checkpoint.Selection.Policy.PublishMode != AutoFixPublishMode.Suggestion)
            throw new InvalidOperationException("Commit checkpoints cannot publish suggestions.");
        ValidateReservedRanges(checkpoint);
        for (var index = 0; index < checkpoint.Progress.Length; index++)
        {
            var progress = checkpoint.Progress[index];
            if (progress.Status != FixContinuationStatus.PublicationReady) continue;
            var item = checkpoint.Selection.Items[index];
            var intent = progress.Publication!;
            var target = progress.ThreadId ?? throw new InvalidOperationException("Missing suggestion target.");
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            Check(guard, ct);
            var threads = await source.GetThreadsAsync(pr, ct).ConfigureAwait(false);
            Check(guard, ct);
            ValidateTarget(item, target, threads, user);
            var posted = threads.SingleOrDefault(t => t.Anchor == intent.Anchor && t.Comments.Count > 0
                && Safe(t.Comments[0], user, intent.Body));
            int suggestionId;
            var replyHead = checkpoint.Selection.HeadSha;
            if (posted is not null)
            {
                suggestionId = posted.Id;
                // Positive old-output evidence permits only its link reconciliation on the current head.
                var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
                Check(guard, ct);
                replyHead = current.SourceCommitSha;
            }
            else
            {
                if (progress.Outcome is SuggestionAttempted or ReplyAttempted)
                    throw new InvalidOperationException("Suggestion write is ambiguous; waiting for safe host evidence.");
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with { Outcome = SuggestionAttempted }, guard, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[index];
                await HostPreflightAsync(pr, checkpoint.Selection.HeadSha, guard, ct).ConfigureAwait(false);
                suggestionId = await source.PostSuggestionThreadAsync(pr, intent.Anchor, intent.Body, ct).ConfigureAwait(false);
                Check(guard, ct);
                if (suggestionId <= 0) throw new InvalidOperationException("Host returned no suggestion identity.");
            }
            var reply = $"{FixCommentFormatter.BotPreamble}\n\nSuggested fix: [thread #{suggestionId}](?discussionId={suggestionId}).\n\n{Marker(checkpoint.Selection, item.Key)}";
            if (!threads.Any(t => t.Id == target && t.Comments.Any(c => Safe(c, user, reply))))
            {
                if (progress.Outcome == ReplyAttempted)
                    throw new InvalidOperationException("Suggestion reply is ambiguous; waiting for safe host evidence.");
                checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with { Outcome = ReplyAttempted }, guard, ct).ConfigureAwait(false);
                progress = checkpoint.Progress[index];
                await HostPreflightAsync(pr, replyHead, guard, ct).ConfigureAwait(false);
                await source.ReplyToThreadAsync(pr, target, reply, ct).ConfigureAwait(false);
                Check(guard, ct);
            }
            await HostPreflightAsync(pr, replyHead, guard, ct).ConfigureAwait(false);
            checkpoint = await AdvanceAsync(checkpoint, item.Key, progress with
            { Status = FixContinuationStatus.Completed, Outcome = "suggestion and target reply confirmed" }, guard, ct).ConfigureAwait(false);
        }
    }

    private static bool Overlaps(ThreadAnchor first, ThreadAnchor second)
        => RepoPath.PathComparer.Equals(RepoPath.Normalize(first.FilePath), RepoPath.Normalize(second.FilePath))
           && first.StartLine <= second.EndLine && second.StartLine <= first.EndLine;

    private static IEnumerable<(string Key, ThreadAnchor Anchor)> ReservedRanges(FixContinuation checkpoint)
    {
        for (var i = 0; i < checkpoint.Selection.Items.Length; i++)
        {
            var item = checkpoint.Selection.Items[i];
            if (checkpoint.Progress[i].Publication is { } intent)
                yield return (item.Key, intent.Anchor);
            else if (item.Proposal is not null && !checkpoint.Progress[i].IsTerminal)
                yield return (item.Key, AnchorOf(item));
        }
    }

    private static void ValidateReservedRanges(FixContinuation checkpoint)
    {
        var ranges = ReservedRanges(checkpoint).ToArray();
        for (var i = 0; i < ranges.Length; i++)
            for (var j = i + 1; j < ranges.Length; j++)
                if (Overlaps(ranges[i].Anchor, ranges[j].Anchor))
                    throw new InvalidOperationException("Selected or persisted fix ranges overlap.");
    }

    private static bool Conflicts(FixContinuation checkpoint, string key, ThreadAnchor anchor,
        IReadOnlyList<PreparedCheckpointFix> accepted)
        => ReservedRanges(checkpoint).Any(range => range.Key != key && Overlaps(range.Anchor, anchor))
           || accepted.Any(fix => fix.Key != key && Overlaps(anchor,
               new(fix.Change.FilePath, fix.Change.StartLine, fix.Change.EndLine)));

    private static int LineDelta(FixFileChange change)
        => LineEditEngine.SplitReplacement(change.Replacement).Length - (change.EndLine - change.StartLine + 1);

    private static int CurrentLine(int original, string path, IReadOnlyList<PreparedCheckpointFix> accepted)
        => checked(original + accepted.Where(fix => RepoPath.PathComparer.Equals(fix.Change.FilePath, path)
            && fix.Change.EndLine < original).Sum(fix => LineDelta(fix.Change)));

    private static int OriginalLine(int current, string path, IReadOnlyList<PreparedCheckpointFix> accepted)
    {
        var delta = 0;
        foreach (var fix in accepted.Where(fix => RepoPath.PathComparer.Equals(fix.Change.FilePath, path))
                     .OrderBy(fix => fix.Change.StartLine))
        {
            var start = checked(fix.Change.StartLine + delta);
            if (current < start) break;
            if (current < checked(start + LineEditEngine.SplitReplacement(fix.Change.Replacement).Length))
                throw new InvalidOperationException("Model edit overlaps an accepted selected fix.");
            delta = checked(delta + LineDelta(fix.Change));
        }
        return checked(current - delta);
    }

    private async Task<FixContinuation> LoadAsync(PrKey pr, Guid runId, Func<bool> guard, CancellationToken ct,
        bool allowHeadMovement = false)
    {
        Check(guard, ct);
        var checkpoint = await store.GetFixContinuationAsync(runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Fix checkpoint does not exist.");
        Check(guard, ct);
        checkpoint.Validate();
        if (checkpoint.Selection.RunId != runId || checkpoint.Selection.Pr != pr)
            throw new InvalidOperationException("Fix checkpoint run/PR binding mismatch.");
        await HostPreflightAsync(pr, allowHeadMovement ? null : checkpoint.Selection.HeadSha, guard, ct).ConfigureAwait(false);
        return checkpoint;
    }

    private async Task<FixContinuation> AdvanceAsync(FixContinuation checkpoint, string key,
        FixContinuationProgress next, Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        var result = await store.AdvanceFixContinuationAsync(checkpoint.Selection.RunId, checkpoint.Revision, key, next, ct).ConfigureAwait(false);
        Check(guard, ct);
        return result;
    }

    private async Task PreflightAsync(PrKey pr, FixContinuation checkpoint, RepoCheckout checkout, Func<bool> guard, CancellationToken ct)
    {
        await CheckCheckoutAsync(checkpoint, checkout, guard, ct).ConfigureAwait(false);
        await HostPreflightAsync(pr, checkpoint.Selection.HeadSha, guard, ct).ConfigureAwait(false);
        if (checkout.IsDisposed) throw new InvalidOperationException("Private checkout lease ended.");
    }

    private async Task CheckCheckoutAsync(FixContinuation checkpoint, RepoCheckout checkout, Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        if (checkout.IsDisposed) throw new InvalidOperationException("Private checkout lease ended.");
        var head = await git.GetHeadShaAsync(checkout.Path, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (checkout.IsDisposed) throw new InvalidOperationException("Private checkout lease ended.");
        if (!string.Equals(head, checkpoint.Selection.HeadSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Private checkout HEAD differs from selected head.");
    }

    private async Task HostPreflightAsync(PrKey pr, string? head, Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        var current = await source.GetPullRequestAsync(pr, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (current.Id != pr.PrId || current.IsDraft
            || (head is not null && !string.Equals(current.SourceCommitSha, head, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Selected PR head changed or is not writable.");
    }

    private static void Check(Func<bool> guard, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
    }
    private static int Index(FixContinuation checkpoint, string key)
    {
        for (var i = 0; i < checkpoint.Selection.Items.Length; i++)
            if (checkpoint.Selection.Items[i].Key == key) return i;
        throw new InvalidOperationException("Fix was not selected by this checkpoint.");
    }
    private static string PathOf(SelectedFixWork item) => RepoPath.Normalize(AnchorOf(item).FilePath);
    private static ThreadAnchor AnchorOf(SelectedFixWork item) => item.Command?.Anchor
        ?? new(item.Proposal!.FilePath, item.Proposal.StartLine, item.Proposal.EndLine);
    private static bool Safe(ThreadComment comment, CurrentUser user, string body)
        => comment.IsBot && comment.AuthorId == user.Id && comment.Text == body;
    private static void ValidateTarget(SelectedFixWork item, int id, IReadOnlyList<ReviewThread> threads, CurrentUser user)
    {
        var thread = threads.SingleOrDefault(t => t.Id == id);
        if (item.SourceTarget is { } sourceTarget)
        {
            if (thread is null || !sourceTarget.Matches(thread, item.Key, user))
                throw new InvalidOperationException("Target lacks the frozen source publication evidence.");
            return;
        }
        var anchor = AnchorOf(item);
        if (thread is null || thread.Anchor != anchor || (item.Command is not null && item.Command.ThreadId != id)
            || (item.Proposal is not null && (thread.DedupeKey != item.Key
                || thread.Comments.Count == 0 || !thread.Comments[0].IsBot || thread.Comments[0].AuthorId != user.Id)))
            throw new InvalidOperationException("Target thread/anchor does not match the selected fix.");
    }
    private static string Marker(FixContinuationSelection selection, string key)
        => $"<!-- reviewforge-fix:{selection.RunId:N}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(selection.HeadSha + "\n" + key)))} -->";
}

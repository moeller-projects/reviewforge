using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Commits;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve.Stages;

public sealed class ReplyCommentsStage(
    IPullRequestSource source,
    IFindingStore store,
    bool setFixedStatus,
    ILogger<ReplyCommentsStage>? logger = null,
    ITextTemplateRenderer? renderer = null,
    IGitOps? git = null,
    string? pat = null) : IReviewStage
{
    private readonly ITextTemplateRenderer _Templates = renderer ?? ScribanTextTemplateRenderer.Default;
    public string Name => "reply-comments";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        await ResolveIntentRecovery.ReconcileAsync(ctx, store, ct).ConfigureAwait(false);
        if (git is not null)
        {
            var intents = await store.GetUnconfirmedPushedFixesAsync(ctx.Pr, ct).ConfigureAwait(false);
            var pr = ctx.RequirePullRequest();
            if (pr.SourceRefName is { } reference && reference.StartsWith("refs/heads/", StringComparison.Ordinal))
                foreach (var run in intents.Where(row => row.DedupeKey.StartsWith("resolve:", StringComparison.Ordinal)).GroupBy(row => row.RunId))
                    await new GuardedPush(git, store, pat).ConfirmReachableAsync(ctx.Pr, run.Key, ctx.RequireRepoDir(),
                        pr.CloneUrl, reference[11..], () => ctx.PublishGuard?.Invoke() ?? true, ct).ConfigureAwait(false);
        }
        var unresolved = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        var actions = unresolved.Where(a => !a.ReplyPosted).OrderBy(a => a.RunId == ctx.RunId ? 1 : 0).ThenBy(a => a.Id).ToArray();
        logger?.LogDebug("reply processing: storedActions={StoredActionCount}, pendingReplies={PendingReplyCount}, currentApplied={AppliedResolutionCount}",
            unresolved.Count, actions.Length, resolve.AppliedResolutions.Count);
        var threads = ctx.Fetch.Threads.ToDictionary(t => t.Id);
        var replies = 0;
        var awaitingConfirmation = new HashSet<int>();
        foreach (var pendingAction in actions)
        {
            var action = pendingAction;
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before resolve reply on thread {action.ThreadId}");
            var body = action.ReplyText ?? ResolveReplyFormatter.Format(ctx, action, _Templates);
            var managed = body.Contains($"<!-- reviewforge-resolve:{action.RunId:N} -->", StringComparison.Ordinal);
            var requiresPush = managed && action.Outcome == ResolutionOutcome.Fixed;
            var canonical = requiresPush ? (await store.GetPushedFixesAsync(ctx.Pr, action.RunId, ct).ConfigureAwait(false))
                .SingleOrDefault(row => row.DedupeKey == $"resolve:{action.ThreadId}") : null;
            if (requiresPush && (canonical is null || !canonical.Pushed || canonical.CommitSha != action.CommitSha))
            {
                awaitingConfirmation.Add(action.Id);
                continue;
            }
            if (canonical?.ReplyPosted == true)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before confirming recovered resolve reply");
                if (MayMarkFixed(threads, action))
                    await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after recovered resolve status");
                await store.MarkResolveActionRepliedAsync(action.Id, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after recovered resolve confirmation");
                continue;
            }
            string? observedHead = null;
            if (managed)
            {
                var currentPr = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve reply head read");
                if (currentPr.Id != ctx.Pr.PrId || currentPr.IsDraft) throw new InvalidOperationException("Resolve reply PR is not writable.");
                observedHead = currentPr.SourceCommitSha;
                var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
                var live = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve reply evidence reads");
                var observed = live.SingleOrDefault(thread => thread.Id == action.ThreadId);
                if (observed?.Comments.Any(comment => comment.IsBot && comment.AuthorId == user.Id && comment.Text == body) == true)
                {
                    if (MayMarkFixed(threads, action))
                    {
                        PublishGuardChecks.ThrowIfClaimLost(ctx, "before recovered resolve status");
                        await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
                    }
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "after recovered resolve status");
                    if (canonical is not null) await store.MarkPushedFixRepliedAsync(canonical.Id, ct).ConfigureAwait(false);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "after canonical resolve confirmation");
                    await store.MarkResolveActionRepliedAsync(action.Id, ct).ConfigureAwait(false);
                    PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve action confirmation");
                    continue;
                }
            }
            if (managed && action.ReplyAttempted)
                throw new InvalidOperationException("Resolve reply outcome unknown; awaiting current-bot host evidence.");
            if (action.ReplyText is null)
            {
                action = action with {ReplyText = body};
                await store.SaveResolveActionsAsync(ctx.Pr, action.RunId, [action], ct).ConfigureAwait(false);
            }

            if (!managed && threads.TryGetValue(action.ThreadId, out var thread)
                && thread.LastNonSystemComment is {IsBot: true} last
                && string.Equals(last.Text, body, StringComparison.Ordinal))
            {
                if (MayMarkFixed(threads, action))
                    await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
                ResolveTelemetry.ResolveRepliesDeduped.Add(1, new TagList {{"outcome", action.Outcome.ToString().ToLowerInvariant()}});
                if (canonical is not null) await store.MarkPushedFixRepliedAsync(canonical.Id, ct).ConfigureAwait(false);
                await store.MarkResolveActionRepliedAsync(action.Id, ct).ConfigureAwait(false);
                logger?.LogDebug("reply deduplicated: outcome={Outcome}, markFixed={MarkFixed}", action.Outcome, MayMarkFixed(threads, action));
                continue;
            }

            if (managed)
            {
                await store.MarkResolveActionReplyAttemptedAsync(action.Id, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after persisting resolve reply attempt");
            }
            if (observedHead is not null)
            {
                var currentPr = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
                PublishGuardChecks.ThrowIfClaimLost(ctx, "after final resolve reply head read");
                if (!string.Equals(observedHead, currentPr.SourceCommitSha, StringComparison.OrdinalIgnoreCase) || currentPr.IsDraft)
                    throw new PrHeadChangedException(observedHead, currentPr.SourceCommitSha);
            }
            PublishGuardChecks.ThrowIfClaimLost(ctx, "immediately before resolve reply");
            await source.ReplyToThreadAsync(ctx.Pr, action.ThreadId, body, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve reply");
            if (canonical is not null) await store.MarkPushedFixRepliedAsync(canonical.Id, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after canonical resolve confirmation");
            if (MayMarkFixed(threads, action))
                await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve status write");
            await store.MarkResolveActionRepliedAsync(action.Id, ct).ConfigureAwait(false);
            PublishGuardChecks.ThrowIfClaimLost(ctx, "after resolve reply confirmation");
            logger?.LogDebug("reply posted: outcome={Outcome}, markFixed={MarkFixed}", action.Outcome, MayMarkFixed(threads, action));
            ResolveTelemetry.ResolveRepliesPosted.Add(1, new TagList {{"outcome", action.Outcome.ToString().ToLowerInvariant()}});
            replies++;
        }

        var current = unresolved.Where(a => a.RunId == ctx.RunId && !awaitingConfirmation.Contains(a.Id)).ToArray();
        var summaryKey = $"resolve-{ctx.RunId:D}";
        if (current.Length > 0)
        {
            var existingSummary = threads.Values.FirstOrDefault(t => t.DedupeKey == summaryKey);
            var summaryThreadId = existingSummary?.Id;
            if (summaryThreadId is null)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before resolve summary");
                var commits = current.Where(a => a.Outcome == ResolutionOutcome.Fixed && a.CommitSha is not null)
                    .GroupBy(a => a.CommitSha!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                    .Select(group =>
                    {
                        var subject = resolve.AppliedResolutions.FirstOrDefault(item => item.CommitSha == group.Key)?.CommitSubject;
                        return new
                        {
                            ShortSha = group.Key[..Math.Min(7, group.Key.Length)],
                            Subject = string.IsNullOrWhiteSpace(subject) ? string.Empty : subject,
                        };
                    }).ToArray();
                var summary = _Templates.Render("Comments/resolve-summary", new
                {
                    Preamble = CommentFormatter.BotPreamble,
                    Nl = Environment.NewLine,
                    Commits = commits,
                    Deferred = string.Join(", ", current.Where(a => a.Outcome == ResolutionOutcome.Deferred).Select(a => $"#{a.ThreadId}")),
                    Verification = resolve.ResolveVerificationStatus,
                });
                summaryThreadId = await source.PostGeneralCommentAsync(
                    ctx.Pr, summary.TrimEnd(), summaryKey, ct).ConfigureAwait(false);
                logger?.LogDebug("resolve summary posted: currentActions={CurrentActionCount}", current.Length);
            }

            if (current.All(a => a.Outcome != ResolutionOutcome.Deferred) && existingSummary?.Status != ReviewThreadStatus.Closed)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before closing resolve summary");
                await source.SetThreadStatusAsync(ctx.Pr, summaryThreadId.Value, ReviewThreadStatus.Closed, ct)
                    .ConfigureAwait(false);
            }
        }

        logger?.LogInformation("resolve replies posted: {Count}", replies);
    }

    /// <summary>Fixed-status writes close the thread for every participant — allowed only on
    /// the bot's own finding threads (dedupe-key stamped), only for Fixed outcomes, and only
    /// when the operator opted in. A human-authored thread is never resolved by the bot.</summary>
    private bool MayMarkFixed(IReadOnlyDictionary<int, ReviewThread> threads, ResolveAction action)
        => setFixedStatus
           && action.Outcome == ResolutionOutcome.Fixed
           && threads.TryGetValue(action.ThreadId, out var thread)
           && thread.DedupeKey is not null;

}

using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve.Stages;

public sealed class ReplyCommentsStage(
    IPullRequestSource source,
    IFindingStore store,
    bool setFixedStatus,
    ILogger<ReplyCommentsStage>? logger = null,
    ITextTemplateRenderer? renderer = null) : IReviewStage
{
    private readonly ITextTemplateRenderer _Templates = renderer ?? ScribanTextTemplateRenderer.Default;
    public string Name => "reply-comments";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        var pendingIntents = await store.GetUnrepliedResolvePushIntentsAsync(ctx.Pr, ct).ConfigureAwait(false);
        foreach (var intent in pendingIntents)
            await ResolvePushIntentReplier.ReplyAsync(ctx, intent, ctx.Fetch.Threads, source, store,
                setFixedStatus, logger, ct).ConfigureAwait(false);
        var currentIntent = await store.GetResolvePushIntentAsync(ctx.Pr, ctx.RunId, ct).ConfigureAwait(false);
        var unresolved = await store.GetResolveActionsAsync(ctx.Pr, [], ct).ConfigureAwait(false);
        unresolved = unresolved.Where(a => a.Outcome != ResolutionOutcome.PushUnconfirmed).ToArray();
        var actions = unresolved.Where(a => !a.ReplyPosted).OrderBy(a => a.RunId == ctx.RunId ? 1 : 0).ThenBy(a => a.Id).ToArray();
        logger?.LogDebug("reply processing: storedActions={StoredActionCount}, pendingReplies={PendingReplyCount}, currentApplied={AppliedResolutionCount}",
            unresolved.Count, actions.Length, resolve.AppliedResolutions.Count);
        var threads = ctx.Fetch.Threads.ToDictionary(t => t.Id);
        var applied = resolve.AppliedResolutions.ToDictionary(r => r.ThreadId);
        var replies = 0;
        foreach (var pendingAction in actions)
        {
            var action = pendingAction;
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before resolve reply on thread {action.ThreadId}");
            var body = action.ReplyText ?? CommentFormatter.WithBotPreamble(FormatOutcome(ctx, action, applied, _Templates), _Templates);
            if (action.ReplyText is null)
            {
                action = action with {ReplyText = body};
                await store.SaveResolveActionsAsync(ctx.Pr, action.RunId, [action], ct).ConfigureAwait(false);
            }

            if (threads.TryGetValue(action.ThreadId, out var thread)
                && thread.LastNonSystemComment is {IsBot: true} last
                && string.Equals(last.Text, body, StringComparison.Ordinal))
            {
                await MarkRepliedAsync(action.Id).ConfigureAwait(false);
                if (MayMarkFixed(threads, action))
                {
                    PublishGuardChecks.ThrowIfClaimLost(ctx, $"before resolve status on thread {action.ThreadId}");
                    await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
                }
                ResolveTelemetry.ResolveRepliesDeduped.Add(1, new TagList {{"outcome", action.Outcome.ToString().ToLowerInvariant()}});
                logger?.LogDebug("reply deduplicated: outcome={Outcome}, markFixed={MarkFixed}", action.Outcome, MayMarkFixed(threads, action));
                continue;
            }

            PublishGuardChecks.ThrowIfClaimLost(ctx, $"at resolve reply on thread {action.ThreadId}");
            await source.ReplyToThreadAsync(ctx.Pr, action.ThreadId, body, ct).ConfigureAwait(false);
            // A confirmed reply survives lease cancellation even if its optional status write is fenced out.
            await MarkRepliedAsync(action.Id).ConfigureAwait(false);
            if (MayMarkFixed(threads, action))
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, $"before resolve status on thread {action.ThreadId}");
                await source.SetThreadStatusAsync(ctx.Pr, action.ThreadId, ReviewThreadStatus.Fixed, ct).ConfigureAwait(false);
            }
            logger?.LogDebug("reply posted: outcome={Outcome}, markFixed={MarkFixed}", action.Outcome, MayMarkFixed(threads, action));
            ResolveTelemetry.ResolveRepliesPosted.Add(1, new TagList {{"outcome", action.Outcome.ToString().ToLowerInvariant()}});
            replies++;
        }

        var current = unresolved.Where(a => a.RunId == ctx.RunId).ToArray();
        var summaryKey = $"resolve-{ctx.RunId:D}";
        if (current.Length > 0 && currentIntent is null)
        {
            var existingSummary = threads.Values.FirstOrDefault(t => t.DedupeKey == summaryKey);
            var summaryThreadId = existingSummary?.Id;
            if (summaryThreadId is null)
            {
                PublishGuardChecks.ThrowIfClaimLost(ctx, "before resolve summary");
                var summary = FormatSummary(ctx, current, resolve.AppliedResolutions, _Templates);
                summaryThreadId = await source.PostGeneralCommentAsync(
                    ctx.Pr, summary, summaryKey, ct).ConfigureAwait(false);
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

    private async Task MarkRepliedAsync(int id)
    {
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.MarkResolveActionRepliedAsync(id, audit.Token).ConfigureAwait(false);
    }

    /// <summary>Fixed-status writes close the thread for every participant — allowed only on
    /// the bot's own finding threads (dedupe-key stamped), only for Fixed outcomes, and only
    /// when the operator opted in. A human-authored thread is never resolved by the bot.</summary>
    private bool MayMarkFixed(IReadOnlyDictionary<int, ReviewThread> threads, ResolveAction action)
        => setFixedStatus
           && action.Outcome == ResolutionOutcome.Fixed
           && threads.TryGetValue(action.ThreadId, out var thread)
           && thread.DedupeKey is not null
           && !thread.IsDecision;

    internal static string FormatOutcome(ReviewContext ctx, ResolveAction action,
        IReadOnlyDictionary<int, AppliedResolution> applied, ITextTemplateRenderer renderer)
    {
        var resolve = ctx.RequireResolveState();
        var evidence = resolve.ThreadVerdicts.FirstOrDefault(v => v.ThreadId == action.ThreadId)?.Evidence;
        var detail = resolve.ResolutionDetails.GetValueOrDefault(action.ThreadId);
        var head = action.Outcome == ResolutionOutcome.AlreadyFixed ? ctx.RequirePullRequest().SourceCommitSha : string.Empty;
        return renderer.Render("Comments/resolve-outcome", new
        {
            Outcome = action.Outcome.ToString(),
            ShortSha = action.CommitSha is { } sha ? sha[..Math.Min(7, sha.Length)] : null,
            Subject = applied.GetValueOrDefault(action.ThreadId)?.CommitSubject,
            Detail = detail,
            Evidence = evidence,
            resolve.ThreadVerdicts.FirstOrDefault(v => v.ThreadId == action.ThreadId)?.Answer,
            HeadSha = head[..Math.Min(7, head.Length)],
        });
    }

    internal static string FormatSummary(ReviewContext ctx, IReadOnlyList<ResolveAction> actions,
        IReadOnlyList<AppliedResolution> applied, ITextTemplateRenderer renderer)
    {
        var resolve = ctx.RequireResolveState();
        var commits = actions.Where(a => a.CommitSha is not null)
            .GroupBy(a => a.CommitSha!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                var subject = applied.FirstOrDefault(item => item.CommitSha == group.Key)?.CommitSubject;
                return new
                {
                    ShortSha = group.Key[..Math.Min(7, group.Key.Length)],
                    Subject = string.IsNullOrWhiteSpace(subject) ? string.Empty : subject,
                };
            }).ToArray();
        return renderer.Render("Comments/resolve-summary", new
        {
            Preamble = CommentFormatter.BotPreamble,
            Nl = Environment.NewLine,
            Commits = commits,
            Deferred = string.Join(", ", actions.Where(a => a.Outcome == ResolutionOutcome.Deferred).Select(a => $"#{a.ThreadId}")),
            Verification = resolve.ResolveVerificationStatus,
        }).TrimEnd();
    }
}

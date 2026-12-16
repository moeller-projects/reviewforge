using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

public sealed record DiscoveryRunPlan(PullRequestCandidate Candidate, RunKind Kind, ResolveCommand? Command);
public sealed record DiscoveryCandidateAssessment(DiscoveryRunPlan? Plan, string Reason);

/// <summary>Read-only assessment of new work. Claims and external writes belong to scheduling.</summary>
public sealed class DiscoveryCandidateEvaluator(
    IPullRequestSource source,
    IFindingStore store,
    InFlightClaims claims,
    DiscoveryOptions options,
    ResolveOptions? resolveOptions = null,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private readonly DiscoveryRules _Rules = new(options.TargetBranches, options.Creators,
        options.AllowAllCreators);

    public async Task<DiscoveryCandidateAssessment> EvaluateAsync(PullRequestCandidate candidate, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cheap = DiscoveryFilter.Evaluate(candidate, linkedWorkItemCount: 1, lastReviewedHeadSha: null, _Rules);
        if (!cheap.Interesting) return new(null, cheap.Reason);
        var draftRun = cheap.Kind == RunKind.ReviewDraft;
        IReadOnlyList<ReviewThread>? threads = null;
        ResolveCommand? command = null;
        var resolveRun = false;
        if (!draftRun && resolveOptions is { Enabled: true }
            && resolveOptions.AllowedAuthors.Contains(candidate.Pr.CreatorId, StringComparer.OrdinalIgnoreCase))
        {
            var previous = await store.GetLastCompletedResolveRunAsync(candidate.Key, ct);
            var watermark = previous?.LastObservedCommentAt ?? previous?.CompletedAt;
            threads = await source.GetThreadsAsync(candidate.Key, ct);
            command = ResolveCommandDetector.Scan(threads, candidate.Pr.CreatorId, watermark)
                .OrderBy(c => c.PublishedAt).LastOrDefault();
            var newHumanComment = threads.Where(t => !t.IsDecision).SelectMany(t => t.Comments)
                .Any(c => c.IsHuman && !RetiredCommandDetector.IsFixit(c.Text)
                    && (watermark is null || c.PublishedAt > watermark));
            var deferredIds = (await store.GetResolveActionsAsync(candidate.Key, [], ct))
                .Where(a => a.Outcome == ResolutionOutcome.Deferred).Select(a => a.ThreadId).ToHashSet();
            var hasDeferredActions = threads.Any(t => deferredIds.Contains(t.Id) && !t.IsDecision
                && t.Status is not (ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed)
                && t.Comments.Any(c => c.IsHuman));
            resolveRun = command is not null || (resolveOptions.DiscoveryEnabled
                && (hasDeferredActions || (!resolveOptions.RequireCommand && newHumanComment)));
        }

        var workItems = await source.GetLinkedWorkItemsAsync(candidate.Key, ct);
        var workItemDecision = DiscoveryFilter.Evaluate(candidate, workItems.Count, null, _Rules);
        if (!workItemDecision.Interesting && !resolveRun) return new(null, workItemDecision.Reason);

        if (draftRun && await store.HasCompletedDraftAsync(candidate.Key, candidate.Pr.SourceCommitSha, ct))
            return new(null, "head already reviewed");

        var prior = draftRun ? null : await store.GetLastCompletedRunAsync(candidate.Key, ct);
        var hasNewHumanComments = false;
        if (prior is not null && string.Equals(candidate.Pr.SourceCommitSha, prior.HeadSha, StringComparison.Ordinal))
        {
            threads ??= await source.GetThreadsAsync(candidate.Key, ct);
            var watermark = prior.LastObservedCommentAt ?? prior.CompletedAt;
            hasNewHumanComments = threads.SelectMany(t => t.Comments)
                .Any(c => c.IsHuman && !RetiredCommandDetector.IsFixit(c.Text) && c.PublishedAt > watermark);
        }
        if (!resolveRun)
        {
            var headDecision = DiscoveryFilter.Evaluate(candidate, workItems.Count, prior?.HeadSha, _Rules, hasNewHumanComments);
            if (!headDecision.Interesting) return new(null, headDecision.Reason);
        }

        // A live owner takes precedence over backoff; scheduling still acquires the authoritative claim.
        if (claims.IsClaimed(candidate.Key)) return new(null, "review already in flight");
        if (command is null)
        {
            var recent = await store.GetRecentRunsAsync(candidate.Key, 10, ct);
            var blockedUntil = FailureBackoff.BlockedUntil(recent, candidate.Pr.SourceCommitSha, _Clock.GetUtcNow(),
                new(options.FailureBackoffBase, options.FailureBackoffMax));
            if (blockedUntil is not null) return new(null, $"head failing; backoff until {blockedUntil.Value:u}");
        }

        var kind = resolveRun ? RunKind.Resolve : cheap.Kind!.Value;
        return new(new(candidate, kind, command), string.Empty);
    }
}

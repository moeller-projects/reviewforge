using Microsoft.Extensions.AI;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

/// <summary>In-memory IPullRequestSource recording every write.</summary>
public class FakePullRequestSource : IPullRequestSource
{
    private readonly object _Gate = new();
    private int _NextThreadId = 1000;
    private int _OpenPullRequestsFetches;
    private int _WorkItemFetches;
    private int _ThreadFetches;
    public List<PullRequestCandidate> OpenPullRequests { get; set; } = [];
    public int OpenPullRequestsFetches => _OpenPullRequestsFetches;
    public int WorkItemFetches => _WorkItemFetches;

    public PullRequest Pr { get; set; } = new(
        1, "title", "desc", "head-sha", "base-sha", "https://clone", IsDraft: false,
        CreatorId: "creator-1", CreatorName: "PR Author", SourceRefName: "refs/heads/feature/test");

    public Dictionary<PrKey, PullRequest> PullRequestsByKey { get; } = [];
    public List<WorkItem> WorkItems { get; set; } = [];
    public List<ChangedFile> ChangedFiles { get; set; } = [];
    public List<ReviewThread> Threads { get; set; } = [];
    public CurrentUser User { get; set; } = new("user-1", "reviewforge bot");
    public int ThreadFetches => _ThreadFetches;

    /// <summary>Optional barrier armed to prove concurrency in discovery tests; trips when
    /// <see cref="WorkItems"/> is awaited by that many concurrent callers.</summary>
    public Barrier? WorkItemBarrier { get; set; }

    public List<(RichFinding Finding, int ThreadId)> PostedFindings { get; } = [];
    public List<string> PostedFindingBodies { get; } = [];
    public List<(ThreadAnchor Anchor, string Body, int ThreadId)> PostedSuggestions { get; } = [];
    public List<string?> PostedSuggestionDedupeKeys { get; } = [];
    public List<string> GeneralComments { get; } = [];
    public List<string?> GeneralCommentDedupeKeys { get; } = [];
    public List<(int ThreadId, string Text)> Replies { get; } = [];
    public List<(int ThreadId, ReviewThreadStatus Status)> StatusChanges { get; } = [];
    public List<(string ReviewerId, ReviewerVote Vote)> Votes { get; } = [];

    /// <summary>When set, PostFindingThreadAsync throws for a finding with this dedupe key
    /// (deterministic partial-failure tests).</summary>
    public string? ThrowOnPostKey { get; set; }

    /// <summary>Test hook after an external post succeeds (disconnect/concurrency races).</summary>
    public Action? AfterPost { get; set; }

    /// <summary>Test hook after a reply is attempted (ambiguous response/visibility races).</summary>
    public Action<int, string>? AfterReply { get; set; }

    /// <summary>When set, the Nth PostFindingThreadAsync call throws (order-agnostic partial failure).</summary>
    public int? ThrowOnNthPost { get; set; }

    private int _PostCount;

    /// <summary>Test hook before PR retrieval (head/claim/cancellation races).</summary>
    public Action? BeforeGetPullRequest { get; set; }

    /// <summary>Optional exception for PR retrieval tests.</summary>
    public Exception? ThrowOnGetPullRequest { get; set; }

    /// <summary>Optional exception for discovery fetch tests.</summary>
    public Exception? ThrowOnGetOpenPullRequests { get; set; }

    /// <summary>Optional exception for linked work-item fetch tests.</summary>
    public Exception? ThrowOnGetLinkedWorkItems { get; set; }

    public virtual Task<PullRequest> GetPullRequestAsync(PrKey pr, CancellationToken ct)
    {
        BeforeGetPullRequest?.Invoke();
        if (ThrowOnGetPullRequest is { } error)
        {
            return Task.FromException<PullRequest>(error);
        }

        return Task.FromResult(PullRequestsByKey.TryGetValue(pr, out var pullRequest) ? pullRequest : Pr);
    }

    public virtual Task<IReadOnlyList<PullRequestCandidate>> GetOpenPullRequestsAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref _OpenPullRequestsFetches);
        if (ThrowOnGetOpenPullRequests is { } error)
        {
            return Task.FromException<IReadOnlyList<PullRequestCandidate>>(error);
        }

        return Task.FromResult<IReadOnlyList<PullRequestCandidate>>(OpenPullRequests);
    }

    public PullRequestInventory Inventory { get; set; } = new([], true, []);
    public int InventoryFetches { get; private set; }

    public Exception? ThrowOnGetInventory { get; set; }

    public virtual Task<PullRequestInventory> GetOpenPullRequestInventoryAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        InventoryFetches++;
        return ThrowOnGetInventory is { } error ? Task.FromException<PullRequestInventory>(error) : Task.FromResult(Inventory);
    }

    public virtual async Task<IReadOnlyList<WorkItem>> GetLinkedWorkItemsAsync(PrKey pr, CancellationToken ct)
    {
        Interlocked.Increment(ref _WorkItemFetches);
        if (ThrowOnGetLinkedWorkItems is { } error)
        {
            throw error;
        }

        if (WorkItemBarrier is not null && !WorkItemBarrier.SignalAndWait(TimeSpan.FromSeconds(10)))
        {
            throw new TimeoutException("work-item fetches did not overlap");
        }

        return WorkItems;
    }

    public virtual Task<IReadOnlyList<ChangedFile>> GetChangedFilesAsync(PrKey pr, CancellationToken ct) => Task.FromResult<IReadOnlyList<ChangedFile>>(ChangedFiles);

    public virtual Task<IReadOnlyList<ReviewThread>> GetThreadsAsync(PrKey pr, CancellationToken ct)
    {
        Interlocked.Increment(ref _ThreadFetches);
        return Task.FromResult<IReadOnlyList<ReviewThread>>(Threads);
    }

    public virtual Task<CurrentUser> GetCurrentUserAsync(CancellationToken ct) => Task.FromResult(User);

    public virtual Task<int> PostFindingThreadAsync(PrKey pr, RichFinding finding, CancellationToken ct)
    {
        lock (_Gate)
        {
            if (ThrowOnNthPost is { } nth && ++_PostCount == nth)
            {
                throw new InvalidOperationException($"post #{nth} failed");
            }

            if (ThrowOnPostKey is not null && finding.DedupeKey == ThrowOnPostKey)
            {
                throw new InvalidOperationException($"post of {finding.DedupeKey} failed");
            }

            var id = _NextThreadId++;
            PostedFindings.Add((finding, id));
            PostedFindingBodies.Add(CommentFormatter.FormatFinding(finding));
            AfterPost?.Invoke();
            return Task.FromResult(id);
        }
    }

    public virtual Task<int> PostSuggestionThreadAsync(PrKey pr, ThreadAnchor anchor, string body, CancellationToken ct)
    {
        lock (_Gate)
        {
            var id = _NextThreadId++;
            PostedSuggestions.Add((anchor, body, id));
            PostedSuggestionDedupeKeys.Add(null); // structural invariant: never a dedupe key
            return Task.FromResult(id);
        }
    }

    public virtual Task<int> PostGeneralCommentAsync(
        PrKey pr,
        string text,
        string? dedupeKey,
        CancellationToken ct)
    {
        lock (_Gate)
        {
            GeneralComments.Add(text);
            GeneralCommentDedupeKeys.Add(dedupeKey);
            var id = _NextThreadId++;
            AfterPost?.Invoke();
            return Task.FromResult(id);
        }
    }

    public virtual Task ReplyToThreadAsync(PrKey pr, int threadId, string text, CancellationToken ct)
    {
        lock (_Gate)
        {
            Replies.Add((threadId, text));
            AfterReply?.Invoke(threadId, text);
        }

        return Task.CompletedTask;
    }

    public virtual Task SetThreadStatusAsync(PrKey pr, int threadId, ReviewThreadStatus status, CancellationToken ct)
    {
        lock (_Gate)
        {
            StatusChanges.Add((threadId, status));
            var index = Threads.FindIndex(t => t.Id == threadId);
            if (index >= 0) Threads[index] = Threads[index] with { Status = status };
        }

        return Task.CompletedTask;
    }

    public virtual Task SetReviewerVoteAsync(PrKey pr, string reviewerId, ReviewerVote vote, CancellationToken ct)
    {
        lock (_Gate)
        {
            Votes.Add((reviewerId, vote));
        }

        return Task.CompletedTask;
    }
}

/// <summary>FakePullRequestSource with a per-write delay and a global write-order log.</summary>
public class SlowFakePullRequestSource(int delayMs = 0) : FakePullRequestSource
{
    private readonly object _LogGate = new();
    private int _ActiveFindingPosts;
    private int _CommentCount;
    public List<string> WriteLog { get; } = [];
    public int MaxConcurrentFindingPosts { get; private set; }

    private void BeginFindingPost()
    {
        lock (_LogGate)
        {
            _ActiveFindingPosts++;
            MaxConcurrentFindingPosts = Math.Max(MaxConcurrentFindingPosts, _ActiveFindingPosts);
        }
    }

    private void EndFindingPost()
    {
        lock (_LogGate)
        {
            _ActiveFindingPosts--;
        }
    }

    private async Task DelayAsync(CancellationToken ct)
    {
        if (delayMs > 0)
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
    }

    public override async Task<int> PostFindingThreadAsync(PrKey pr, RichFinding finding, CancellationToken ct)
    {
        BeginFindingPost();
        try
        {
            await DelayAsync(ct);
            var threadId = await base.PostFindingThreadAsync(pr, finding, ct);
            lock (_LogGate)
            {
                WriteLog.Add($"finding {finding.DedupeKey}");
            }

            return threadId;
        }
        finally
        {
            EndFindingPost();
        }
    }

    public override async Task<int> PostGeneralCommentAsync(
        PrKey pr,
        string text,
        string? dedupeKey,
        CancellationToken ct)
    {
        await DelayAsync(ct);
        var threadId = await base.PostGeneralCommentAsync(pr, text, dedupeKey, ct);
        lock (_LogGate)
        {
            WriteLog.Add($"comment {_CommentCount++}");
        }

        return threadId;
    }

    public override async Task ReplyToThreadAsync(PrKey pr, int threadId, string text, CancellationToken ct)
    {
        await DelayAsync(ct);
        await base.ReplyToThreadAsync(pr, threadId, text, ct);
    }

    public override async Task SetThreadStatusAsync(PrKey pr, int threadId, ReviewThreadStatus status, CancellationToken ct)
    {
        await DelayAsync(ct);
        await base.SetThreadStatusAsync(pr, threadId, status, ct);
    }

    public override async Task SetReviewerVoteAsync(PrKey pr, string reviewerId, ReviewerVote vote, CancellationToken ct)
    {
        await DelayAsync(ct);
        await base.SetReviewerVoteAsync(pr, reviewerId, vote, ct);
    }
}

/// <summary>In-memory IFindingStore.</summary>
public partial class FakeFindingStore : IFindingStore, IFindingDecisionStore, IRunHistoryStore
{
    public List<ReviewRun> Runs { get; } = [];
    public int SummaryReads { get; private set; }
    public IReadOnlyCollection<Guid> SummaryDetailIds { get; private set; } = [];
    public IReadOnlyCollection<Guid> SummaryObservedIds { get; private set; } = [];
    public int SummaryMaterialized { get; private set; }

    public Task<IReadOnlyList<RunSummary>> GetRunSummariesAsync(IReadOnlyCollection<CurrentHeadQuery> heads,
        IReadOnlyCollection<Guid> observedRunIds, IReadOnlyCollection<Guid> detailRunIds, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        SummaryReads++;
        SummaryDetailIds = detailRunIds;
        SummaryObservedIds = observedRunIds;
        var selected = new HashSet<Guid>(detailRunIds);
        foreach (var h in heads.Distinct())
        {
            var candidates = Runs.Where(r => r.Pr == h.Pr && !observedRunIds.Contains(r.Id))
                .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id.ToString(), StringComparer.Ordinal).ToArray();
            var reviews = candidates.Where(r => r.Pipeline == "Review").ToArray();
            var current = reviews.Where(r => r.HeadSha == h.HeadSha).ToArray();
            foreach (var r in new[] { reviews.FirstOrDefault(), current.FirstOrDefault(),
                current.FirstOrDefault(r => r.Success && r.CompletedAt is not null),
                candidates.FirstOrDefault(r => r.CompletedAt is null) })
                if (r is not null) selected.Add(r.Id);
        }
        var prs = heads.Select(h => h.Pr).ToHashSet();
        var summaries = Runs.Where(r => prs.Contains(r.Pr) && selected.Contains(r.Id))
            .Select(r => new RunSummary(r.Id, r.Pr, r.HeadSha, r.Pipeline, r.StartedAt, r.CompletedAt,
                r.Success, r.Findings.Count(f => !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))))
            .ToArray();
        SummaryMaterialized = summaries.Length;
        return Task.FromResult<IReadOnlyList<RunSummary>>(summaries);
    }
    public PriorRun? LastRun { get; set; }
    private int _LastRunFetches;
    public int LastRunFetches => _LastRunFetches;
    public List<string> KnownKeys { get; set; } = [];
    public List<(Guid RunId, string Key, int ThreadId)> ThreadIdBackfills { get; } = [];
    public List<ReviewRun> RecentRuns { get; } = [];

    /// <summary>Optional exception for SaveRunAsync failure tests.</summary>
    public Exception? ThrowOnSave { get; set; }

    /// <summary>Optional exception for PingAsync health-check tests.</summary>
    public Exception? ThrowOnPing { get; set; }


    public virtual Task<PriorRun?> GetLastCompletedRunAsync(PrKey pr, CancellationToken ct)
    {
        Interlocked.Increment(ref _LastRunFetches);
        return Task.FromResult(LastRun);
    }

    public virtual Task<IReadOnlyList<ReviewRun>> GetStaleShellsAsync(DateTimeOffset olderThan, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ReviewRun>>(
            [.. Runs.Where(r => r.CompletedAt is null && r.StartedAt < olderThan)]);

    public List<(DateTimeOffset OlderThan, int MinRunsPerPr)> PruneCalls { get; } = [];

    public virtual Task<int> PruneAsync(DateTimeOffset olderThan, int minRunsPerPr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Runs)
        {
            PruneCalls.Add((olderThan, minRunsPerPr));
            var retained = Runs.GroupBy(r => r.Pr).SelectMany(g =>
                g.Reverse().Take(Math.Max(0, minRunsPerPr)).Select(r => r.Id)
                    .Concat(g.Reverse().Where(r => r.CompletedAt is not null && r.Success).Take(1).Select(r => r.Id)))
                .ToHashSet();
            var removed = Runs.Where(r => r.StartedAt < olderThan && !retained.Contains(r.Id)).Select(r => r.Id).ToHashSet();
            Runs.RemoveAll(r => removed.Contains(r.Id));
            RecentRuns.RemoveAll(r => removed.Contains(r.Id));
            _FindingDecisions.RemoveAll(d => removed.Contains(d.RunId));
            return Task.FromResult(removed.Count);
        }
    }

    public virtual Task<IReadOnlyList<string>> GetKnownDedupeKeysAsync(PrKey pr, CancellationToken ct)
    {
        lock (Runs)
        {
            return Task.FromResult<IReadOnlyList<string>>(KnownKeys.Concat(Runs.Where(r => r.Pr == pr)
                .SelectMany(r => r.Findings).Where(f => !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))
                .Select(f => f.DedupeKey)).Distinct(StringComparer.Ordinal).ToArray());
        }
    }

    public virtual Task<IReadOnlySet<long>> GetCommandedFixThreadIdsAsync(PrKey pr, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<long>>(
            Runs.Where(r => r.Pr == pr)
                .SelectMany(r => r.Findings)
                .Where(f => f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))
                .Select(f => f.DedupeKey[AppliedFix.CommandKeyPrefix.Length..])
                .Where(s => long.TryParse(s, out _))
                .Select(long.Parse)
                .ToHashSet());

    public Exception? ThrowOnDiagnosticsUpdate { get; set; }

    public virtual Task UpdateRunDiagnosticsAsync(Guid runId, RunDiagnostics diagnostics, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((ThrowOnDiagnosticsUpdate ?? ThrowOnSave) is { } error) return Task.FromException(error);
        lock (Runs)
        {
            var index = Runs.FindIndex(r => r.Id == runId);
            if (index < 0) return Task.CompletedTask;
            Runs[index] = Runs[index] with { Diagnostics = diagnostics };
            var recentIndex = RecentRuns.FindIndex(r => r.Id == runId);
            if (recentIndex >= 0) RecentRuns[recentIndex] = RecentRuns[recentIndex] with { Diagnostics = diagnostics };
        }
        return Task.CompletedTask;
    }

    public virtual Task SaveRunAsync(ReviewRun run, CancellationToken ct)
    {
        if (ThrowOnSave is { } error)
        {
            return Task.FromException(error);
        }

        lock (Runs)
        {
            // Match SQLite's upsert: existing rows retain durable publication backfills
            // and fix attribution; finalize only adds newly relevant finding rows.
            if (Runs.FirstOrDefault(r => r.Id == run.Id) is { } existing)
            {
                var knownKeys = existing.Findings.Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
                run = run with
                {
                    Findings = existing.Findings.Concat(run.Findings.Where(f => !knownKeys.Contains(f.DedupeKey))).ToArray(),
                    FindingObservations = run.FindingObservations?.ToArray() ?? existing.FindingObservations,
                    Diagnostics = run.Diagnostics ?? existing.Diagnostics,
                };
            }

            // Snapshot the collection as SQLite serialization does, not the caller's mutable list.
            run = run with { FindingObservations = run.FindingObservations?.ToArray() };
            // An UPDATE keeps SQLite rowid/insertion order, including retention ranking.
            var runIndex = Runs.FindIndex(r => r.Id == run.Id);
            if (runIndex >= 0) Runs[runIndex] = run;
            else Runs.Add(run);
            var recentIndex = RecentRuns.FindIndex(r => r.Id == run.Id);
            if (recentIndex >= 0) RecentRuns[recentIndex] = run;
            else RecentRuns.Add(run);
        }
        return Task.CompletedTask;
    }


    public virtual Task SetThreadIdAsync(Guid runId, string dedupeKey, int threadId, CancellationToken ct)
    {
        lock (Runs)
        {
            ThreadIdBackfills.Add((runId, dedupeKey, threadId));
            UpdateFinding(runId, dedupeKey, f => f with {ThreadId = threadId});
        }

        return Task.CompletedTask;
    }

    public virtual Task MarkFindingPublishedAsync(Guid runId, string dedupeKey, int? threadId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Runs)
        {
            if (threadId is { } id)
                ThreadIdBackfills.Add((runId, dedupeKey, id));
            UpdateFinding(runId, dedupeKey, f => f with {Published = true, ThreadId = threadId ?? f.ThreadId});
        }

        return Task.CompletedTask;
    }

    public Exception? ThrowOnPublicationIntent { get; set; }

    public virtual Task SetFindingPublicationAttemptedAsync(Guid runId, string dedupeKey, bool attempted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((ThrowOnPublicationIntent ?? ThrowOnSave) is { } error) return Task.FromException(error);
        lock (Runs)
        {
            var run = Runs.SingleOrDefault(r => r.Id == runId);
            if (run is null || !run.Findings.Any(f => f.DedupeKey == dedupeKey))
                return Task.FromException(new InvalidOperationException("Publication finding is not stored in this run."));
            UpdateFinding(runId, dedupeKey, f => f with { PublicationAttempted = attempted });
            foreach (var records in new[] { Runs, RecentRuns })
            {
                var index = records.FindIndex(r => r.Id == runId);
                if (index >= 0 && records[index].FindingObservations is { } observations)
                    records[index] = records[index] with { FindingObservations = observations.Select(o => o.DedupeKey == dedupeKey
                        ? o with { PublicationAttempted = attempted } : o).ToArray() };
            }
        }
        return Task.CompletedTask;
    }

    public virtual Task RecordFindingPublicationAsync(Guid runId, string dedupeKey, int threadId, bool newlyPosted, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Runs)
        {
            var run = Runs.Single(r => r.Id == runId);
            if (!run.Findings.Any(f => f.DedupeKey == dedupeKey))
                throw new InvalidOperationException("Publication finding is not stored in this run.");
            ThreadIdBackfills.Add((runId, dedupeKey, threadId));
            UpdateFinding(runId, dedupeKey, f => f with { Published = true, ThreadId = threadId });
            if (newlyPosted)
                foreach (var records in new[] { Runs, RecentRuns })
                {
                    var index = records.FindIndex(r => r.Id == runId);
                    if (index >= 0 && records[index].FindingObservations is { } observations)
                        records[index] = records[index] with { FindingObservations = observations.Select(o => o.DedupeKey == dedupeKey
                            ? o with { NewlyPosted = true } : o).ToArray() };
                }
        }
        return Task.CompletedTask;
    }

    private void UpdateFinding(Guid runId, string dedupeKey, Func<StoredFinding, StoredFinding> update)
    {
        foreach (var runs in new[] {Runs, RecentRuns})
        {
            if (runs.FirstOrDefault(r => r.Id == runId) is { } run)
            {
                runs[runs.IndexOf(run)] = run with
                {
                    Findings = run.Findings.Select(f => f.DedupeKey == dedupeKey ? update(f) : f).ToArray(),
                };
            }
        }
    }

    public virtual Task<IReadOnlyList<ReviewRun>> GetRecentRunsAsync(PrKey pr, int count, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ReviewRun>>(
            [.. RecentRuns.Where(r => r.Pr == pr).OrderByDescending(r => r.StartedAt).Take(count)]);

    public Action<Guid>? BeforeGetRun { get; set; }

    public virtual Task<ReviewRun?> GetRunAsync(Guid runId, CancellationToken ct)
    {
        BeforeGetRun?.Invoke(runId);
        return Task.FromResult(Runs.FirstOrDefault(r => r.Id == runId));
    }

    public virtual Task PingAsync(CancellationToken ct)
        => ThrowOnPing is { } error ? Task.FromException(error) : Task.CompletedTask;

    public List<ResolveAction> ResolveActions { get; } = [];
    private int _NextResolveActionId = 1;
    private readonly Dictionary<int, PrKey> _ResolveActionPrs = [];

    public virtual Task<ReviewRun?> GetLastCompletedResolveRunAsync(PrKey pr, CancellationToken ct)
        => Task.FromResult(Runs.Where(r => r.Pr == pr && r.Pipeline == RunKind.Resolve.ToString()
                                                      && r.CompletedAt is not null && r.Success)
            .OrderByDescending(r => r.CompletedAt).FirstOrDefault());

    public virtual Task<IReadOnlyList<ResolveAction>> GetResolveActionsAsync(
        PrKey pr, IReadOnlyCollection<int> threadIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ResolveAction>>(
        [
            .. ResolveActions.Where(a => _ResolveActionPrs.TryGetValue(a.Id, out var key) && key == pr)
                .Where(a => threadIds.Count == 0 || threadIds.Contains(a.ThreadId))
        ]);

    public virtual Task SaveResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            var index = ResolveActions.FindIndex(a =>
                _ResolveActionPrs.TryGetValue(a.Id, out var key) && key == pr && a.ThreadId == action.ThreadId);
            var saved = action with
            {
                Id = index >= 0 ? ResolveActions[index].Id : _NextResolveActionId++,
                RunId = runId, ReplyPosted = false
            };
            if (index >= 0) ResolveActions[index] = saved;
            else ResolveActions.Add(saved);
            _ResolveActionPrs[saved.Id] = pr;
        }

        return Task.CompletedTask;
    }

    public virtual Task MarkResolveActionRepliedAsync(int id, CancellationToken ct)
    {
        var index = ResolveActions.FindIndex(a => a.Id == id);
        if (index >= 0) ResolveActions[index] = ResolveActions[index] with {ReplyPosted = true};
        return Task.CompletedTask;
    }

    // Resolve action persistence is kept in-memory for pipeline tests.

    /// <summary>Pushed-fix rows saved via <see cref="SavePushedFixesAsync"/> (Id assigned
    /// sequentially from 1, Pushed=false intent); <see cref="ConfirmPushedFixesAsync"/> flips
    /// Pushed, <see cref="AbandonPushedFixesAsync"/> drops unconfirmed rows of the run, and
    /// <see cref="MarkPushedFixRepliedAsync"/> flips ReplyPosted.</summary>
    public List<PushedFix> PushedFixes { get; } = [];

    private int _NextPushedFixId = 1;

    public virtual Task SavePushedFixesAsync(PrKey pr, Guid runId, IReadOnlyList<PushedFix> fixes, CancellationToken ct)
    {
        foreach (var fix in fixes)
        {
            PushedFixes.Add(fix with {Id = _NextPushedFixId++, RunId = runId, Pushed = false, ReplyPosted = false});
        }

        return Task.CompletedTask;
    }

    public Exception? ThrowOnConfirmPushedFixes { get; set; }

    public virtual Task<IReadOnlyList<PushedFix>> GetUnconfirmedPushedFixesAsync(PrKey pr, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PushedFix>>([.. PushedFixes.Where(f => !f.Pushed)]);

    public virtual Task ConfirmPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnConfirmPushedFixes is { } error) return Task.FromException(error);
        for (var i = 0; i < PushedFixes.Count; i++)
        {
            if (PushedFixes[i].RunId == runId && !PushedFixes[i].Pushed)
            {
                PushedFixes[i] = PushedFixes[i] with {Pushed = true};
            }
        }

        return Task.CompletedTask;
    }

    public virtual Task AbandonPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        PushedFixes.RemoveAll(f => f.RunId == runId && !f.Pushed);
        return Task.CompletedTask;
    }

    public virtual Task<IReadOnlyList<PushedFix>> GetUnrepliedPushedFixesAsync(PrKey pr, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<PushedFix>>([.. PushedFixes.Where(f => f.Pushed && !f.ReplyPosted)]);

    public virtual Task MarkPushedFixRepliedAsync(int pushedFixId, CancellationToken ct)
    {
        var index = PushedFixes.FindIndex(f => f.Id == pushedFixId);
        if (index >= 0)
        {
            PushedFixes[index] = PushedFixes[index] with {ReplyPosted = true};
        }

        return Task.CompletedTask;
    }
}

/// <summary>Fake git: serves a scripted diff, records checkouts.</summary>
public class FakeGitOps : IGitOps
{
    private readonly object _Gate = new();
    private int _ActiveClones;
    private int _MaxConcurrentClones;
    public string Diff { get; set; } = string.Empty;
    public string MergeBaseSha { get; set; } = "fake-merge-base";
    public string RepoDir { get; set; } = Path.Combine(Path.GetTempPath(), "reviewforge-fake-repo");
    public List<string> Checkouts { get; } = [];
    public List<(string Base, string Head)> EnsuredCommits { get; } = [];
    public List<(string Base, string Head)> DiffRequests { get; } = [];
    public List<(string First, string Second)> MergeBaseRequests { get; } = [];

    /// <summary>Optional exception for diff retrieval tests.</summary>
    public Exception? ThrowOnGetDiff { get; set; }

    public List<(string MirrorPath, string Base, string Head)> Warmups { get; } = [];
    public TimeSpan CloneDelay { get; set; }
    public Func<CancellationToken, Task>? BeforeClone { get; set; }
    public int MaxConcurrentClones => Volatile.Read(ref _MaxConcurrentClones);

    // ---- Write surface (CommitOnHead) ----

    /// <summary>Recorded commits: message + staged paths (null = whole worktree).</summary>
    public List<(string Message, IReadOnlyList<string>? Paths)> Commits { get; } = [];

    /// <summary>Recorded pushes: branch + expected tip the caller pinned.</summary>
    public List<(string Branch, string ExpectedTip)> Pushes { get; } = [];

    /// <summary>Mutable remote tip read by <see cref="GetRemoteTipAsync"/> and validated by
    /// <see cref="PushAsync"/>; tests flip it to trigger the pin failure.</summary>
    public string? RemoteTip { get; set; } = "head-sha";

    /// <summary>Commit info served by <see cref="GetCommitInfoAsync"/> (loop-guard tests).</summary>
    public TipCommitInfo? HeadInfo { get; set; }

    /// <summary>Optional exception for commit failure tests.</summary>
    public Exception? ThrowOnCommit { get; set; }

    /// <summary>Optional exception for push failure tests.</summary>
    public Exception? ThrowOnPush { get; set; }

    private int _CommitCount;

    public virtual Task<string> CommitAsync(
        string repoPath, string message, string authorName, string authorEmail,
        IReadOnlyList<string>? paths, CancellationToken ct)
    {
        if (ThrowOnCommit is { } error)
        {
            return Task.FromException<string>(error);
        }

        lock (_Gate)
        {
            Commits.Add((message, paths));
            return Task.FromResult($"fake-{++_CommitCount:D40}");
        }
    }

    public virtual Task PushAsync(
        string repoPath, string cloneUrl, string remoteBranch, string expectedRemoteTipSha, string? pat, CancellationToken ct)
    {
        if (ThrowOnPush is { } error)
        {
            return Task.FromException(error);
        }

        lock (_Gate)
        {
            if (!string.Equals(RemoteTip, expectedRemoteTipSha, StringComparison.OrdinalIgnoreCase))
            {
                throw new PrHeadChangedException(
                    expectedRemoteTipSha, RemoteTip ?? "(branch missing on remote)");
            }

            Pushes.Add((remoteBranch, expectedRemoteTipSha));
        }

        return Task.CompletedTask;
    }

    public List<(string RepoPath, string Branch)> RemoteTipRequests { get; } = [];

    public virtual Task<string?> GetRemoteTipAsync(
        string repoPath, string cloneUrl, string remoteBranch, string? pat, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_Gate) RemoteTipRequests.Add((repoPath, remoteBranch));
        return Task.FromResult(RemoteTip);
    }

    public Dictionary<(string RepoPath, string CommitSha), Dictionary<string, string>> Trees { get; } = [];
    public Exception? ThrowOnReadBlob { get; set; }
    public List<(string RepoPath, string CommitSha, string Path, long MaxBytes)> BlobReads { get; } = [];
    public List<(string RepoPath, string CommitSha, string Path)> TreeReads { get; } = [];

    private Dictionary<string, string> GetTree(string repoPath, string commitSha)
    {
        GitTreePath.ValidateCommitSha(commitSha);
        return Trees.FirstOrDefault(e => e.Key.RepoPath == repoPath &&
            string.Equals(e.Key.CommitSha, commitSha, StringComparison.OrdinalIgnoreCase)).Value
            ?? throw new InvalidOperationException($"commit {commitSha} not found");
    }

    public virtual Task<GitBlobRead?> ReadBlobAsync(string repoPath, string commitSha, string path, long maxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var normalized = GitTreePath.Normalize(path);
        lock (_Gate)
        {
            BlobReads.Add((repoPath, commitSha, normalized, maxBytes));
            if (ThrowOnReadBlob is { } error) return Task.FromException<GitBlobRead?>(error);
            var tree = GetTree(repoPath, commitSha);
            return Task.FromResult<GitBlobRead?>(tree.TryGetValue(normalized, out var text)
                ? GitBlobRead.FromBytes(System.Text.Encoding.UTF8.GetBytes(text), maxBytes) : null);
        }
    }

    public virtual Task<IReadOnlyList<GitTreeEntry>> ListTreeAsync(string repoPath, string commitSha, string? directory, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = GitTreePath.Normalize(directory ?? "");
        lock (_Gate)
        {
            TreeReads.Add((repoPath, commitSha, normalized));
            var tree = GetTree(repoPath, commitSha);
            var prefix = normalized.Length == 0 ? "" : normalized + "/";
            return Task.FromResult<IReadOnlyList<GitTreeEntry>>(tree.Keys
                .Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && p.Length > prefix.Length)
                .Select(p => prefix + p[prefix.Length..].Split('/')[0]).Distinct(StringComparer.Ordinal)
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => tree.TryGetValue(p, out var text)
                    ? new GitTreeEntry(p, GitTreeEntryKind.File, System.Text.Encoding.UTF8.GetByteCount(text))
                    : new GitTreeEntry(p, GitTreeEntryKind.Directory, null)).ToArray());
        }
    }

    public virtual Task<GitTreeGrepResult> GrepTreeAsync(string repoPath, string commitSha, string pattern,
        string? directory, string? glob, GitGrepBudget budget, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var normalized = GitTreePath.Normalize(directory ?? "");
        lock (_Gate)
        {
            var tree = GetTree(repoPath, commitSha);
            var prefix = normalized.Length == 0 ? "" : normalized + "/";
            var files = tree.Where(e => e.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(e => e.Key, StringComparer.Ordinal)
                .Select(e => (e.Key, (long)System.Text.Encoding.UTF8.GetByteCount(e.Value),
                    (Func<long, GitBlobRead>)(max => GitBlobRead.FromBytes(System.Text.Encoding.UTF8.GetBytes(e.Value), max))));
            return Task.FromResult(GitTreeGrep.Search(files, pattern, glob, budget, ct));
        }
    }

    public HashSet<string> RemoteBranchCommits { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Exception? ThrowOnRemoteBranchCommits { get; set; }
    public List<string> RecoveryBranches { get; } = [];

    public virtual Task<IReadOnlySet<string>> GetCommitsOnRemoteBranchAsync(
        string repoPath, string cloneUrl, string remoteBranch, IReadOnlyCollection<string> commitShas,
        string? pat, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RecoveryBranches.Add(remoteBranch);
        return ThrowOnRemoteBranchCommits is { } error
            ? Task.FromException<IReadOnlySet<string>>(error)
            : Task.FromResult<IReadOnlySet<string>>(commitShas.Where(sha =>
                RemoteBranchCommits.Contains(sha) || string.Equals(sha, RemoteTip, StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    public virtual Task<TipCommitInfo?> GetCommitInfoAsync(string repoPath, string commitSha, CancellationToken ct)
        => Task.FromResult(HeadInfo);

    public virtual async Task<string> CloneOrOpenAsync(
        string cloneUrl, string workDir, string? pat, CancellationToken ct, string? mirrorPath = null)
    {
        Directory.CreateDirectory(workDir);
        var active = Interlocked.Increment(ref _ActiveClones);
        while (true)
        {
            var observed = Volatile.Read(ref _MaxConcurrentClones);
            if (active <= observed || Interlocked.CompareExchange(ref _MaxConcurrentClones, active, observed) == observed)
            {
                break;
            }
        }

        try
        {
            if (BeforeClone is not null) await BeforeClone(ct).ConfigureAwait(false);
            if (CloneDelay > TimeSpan.Zero) await Task.Delay(CloneDelay, ct).ConfigureAwait(false);
            return workDir;
        }
        finally { Interlocked.Decrement(ref _ActiveClones); }
    }

    public virtual Task CheckoutAsync(string repoPath, string commitSha, CancellationToken ct)
    {
        lock (_Gate)
        {
            Checkouts.Add(commitSha);
        }

        return Task.CompletedTask;
    }

    public virtual Task<string?> GetHeadShaAsync(string repoPath, CancellationToken ct) => Task.FromResult<string?>(null);

    public virtual Task EnsureCommitsAsync(string repoPath, string cloneUrl, string baseSha, string headSha, string? pat, CancellationToken ct)
    {
        lock (_Gate)
        {
            EnsuredCommits.Add((baseSha, headSha));
        }

        return Task.CompletedTask;
    }

    public virtual Task WarmupMirrorAsync(string mirrorPath, string cloneUrl, string baseSha, string headSha, string? pat, CancellationToken ct)
    {
        lock (_Gate)
        {
            Warmups.Add((mirrorPath, baseSha, headSha));
        }

        return Task.CompletedTask;
    }

    public virtual Task<string> GetDiffAsync(string repoPath, string baseSha, string headSha, CancellationToken ct, DiffBudget? budget = null)
    {
        DiffRequests.Add((baseSha, headSha));
        return ThrowOnGetDiff is { } error ? Task.FromException<string>(error) : Task.FromResult(Diff);
    }

    public virtual Task<string> GetMergeBaseShaAsync(string repoPath, string firstSha, string secondSha, CancellationToken ct)
    {
        MergeBaseRequests.Add((firstSha, secondSha));
        return Task.FromResult(MergeBaseSha);
    }
}

/// <summary>Fake enricher: fixed payload, null, or throwing.</summary>
public class FakeEnricher(string? payload = null, bool throws = false) : IContextEnricher
{
    // Preserve the historical CRG staging key for this legacy test double; new enrichers
    // use their own explicit Name.
    public string Name => "crg";
    public int Calls { get; private set; }

    public Task<string?> EnrichAsync(string repoDir, string diffText, CancellationToken ct)
    {
        Calls++;
        if (throws)
        {
            throw new InvalidOperationException("enricher exploded");
        }

        return Task.FromResult(payload);
    }
}

/// <summary>Factory handing out one scripted chat client. Records the tiers requested via
/// <see cref="Create(ChatTier)"/> so routing tests can assert which model a run used.</summary>
public class FakeChatClientFactory(IChatClient client, string model = "test-model", string? fastModel = null) : IChatClientFactory
{
    /// <summary>Tier sequence passed to <see cref="Create(ChatTier)"/>, in call order.</summary>
    public List<ChatTier> RequestedTiers { get; } = [];
    public Exception? ThrowOnCreate { get; set; }

    public string ModelName(ChatTier tier)
        => tier == ChatTier.Fast && fastModel is not null ? fastModel : model;

    public IChatClient Create(ChatTier tier)
    {
        lock (RequestedTiers) RequestedTiers.Add(tier);
        if (ThrowOnCreate is { } failure) throw failure;
        return client;
    }

    public bool IsTransientFailure(Exception exception)
        => exception is HttpRequestException {StatusCode: null} or TimeoutException;
}

/// <summary>In-memory <see cref="IWorkspaceFs"/> backed by the real filesystem (temp dirs).</summary>
public sealed class FakeWorkspaceFs : IWorkspaceFs
{
    public int MoveFileCalls { get; private set; }
    public bool FileExists(string path) => File.Exists(path);
    public Task<string> ReadAllTextAsync(string path, CancellationToken ct) => File.ReadAllTextAsync(path, ct);
    public Task WriteAllTextAsync(string path, string content, CancellationToken ct) => File.WriteAllTextAsync(path, content, ct);
    public void MoveFile(string source, string destination, bool overwrite)
    {
        File.Move(source, destination, overwrite);
        MoveFileCalls++;
    }

    /// <summary>Optional exception for recursive size enumeration tests.</summary>
    public Exception? ThrowOnEnumerateFilesRecursive { get; set; }

    /// <summary>Optional exception for delete tests.</summary>
    public Exception? ThrowOnDeleteDirectory { get; set; }

    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public bool DirectoryExists(string path) => Directory.Exists(path);

    public IReadOnlyList<string> EnumerateDirectories(string path) => Directory.EnumerateDirectories(path).ToArray();

    public string[] EnumerateFileSystemEntries(string path) => Directory.EnumerateFileSystemEntries(path).ToArray();

    public string[] EnumerateFilesRecursive(string path)
        => ThrowOnEnumerateFilesRecursive is { } error
            ? throw error
            : Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray();

    public long GetFileLength(string path) => new FileInfo(path).Length;

    public DateTime GetLastWriteTimeUtc(string path) => Directory.GetLastWriteTimeUtc(path);

    public DateTime GetCreationTimeUtc(string path) => Directory.GetCreationTimeUtc(path);

    public void SetLastWriteTimeUtc(string path, DateTime timestamp) => Directory.SetLastWriteTimeUtc(path, timestamp);

    public async Task<IDisposable> AcquireExclusiveLockAsync(string path, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when ((ex.HResult & 0xFFFF) is 11 or 32 or 33)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
            }
        }
    }

    public IDisposable? TryAcquireExclusiveLock(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 11 or 32 or 33)
        {
            return null;
        }
    }


    public void DeleteDirectory(string path, bool recursive)
    {
        if (ThrowOnDeleteDirectory is { } error)
        {
            throw error;
        }

        Directory.Delete(path, recursive);
    }
}

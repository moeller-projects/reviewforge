using System.Collections.Immutable;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Read-only selection. The complete authorized snapshot precedes every source finding write.</summary>
/// <remarks>Proposal input is read through the contained RepoPathGuard seam; selection never writes checkout files.</remarks>
public sealed class SelectReviewFixesStage(FindingFixerRegistry registry, AutoFixOptions options,
    IFindingStore store, bool includeSuggestedFix = true, IGitOps? git = null, string? pat = null,
    bool prepareOnly = false) : IReviewStage
{
    public string Name => "select-review-fixes";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        if (!options.Enabled) return;
        // Outstanding legacy push intents still reconcile even though its old mutation stage is no longer routed.
        if (options.IsCommitOnHead && git is not null)
            await new PushedFixRecovery(git, store, pat).ConfirmReachableAsync(ctx, ct).ConfigureAwait(false);
        var pr = ctx.RequirePullRequest();
        var commands = options.EnableThreadFixCommands
            ? ResolveCommandDetector.ScanFixCommands(ctx.Fetch.Threads, pr.CreatorId, ctx.Fetch.PriorRun?.LastObservedCommentAt)
                .OrderBy(c => c.ThreadId).ToArray() : [];
        var unselected = commands.Where(c => ctx.FixThreadId is not null && c.ThreadId != ctx.FixThreadId).ToArray();
        commands = commands.Where(c => ctx.FixThreadId is null || c.ThreadId == ctx.FixThreadId).ToArray();
        if (unselected.Length > 0)
            ctx.FixCommentWatermark = ctx.Fetch.Threads.Where(t => unselected.Any(c => c.ThreadId == t.Id))
                .Select(t => t.LastNonSystemComment!.PublishedAt).Min().AddTicks(-1);
        ctx.AutoFix = ctx.AutoFix with { FixCommands = commands };
        var allowed = !string.IsNullOrWhiteSpace(pr.CreatorId)
            && options.AllowedAuthors.Any(a => string.Equals(a, pr.CreatorId, StringComparison.OrdinalIgnoreCase));
        if (!allowed)
        {
            var reason = options.AllowedAuthors.Length == 0
                ? "auto-fix is disabled on this service — the /fixit command was not run."
                : "auto-fix is not enabled for this pull request author — the /fixit command was not run.";
            ctx.AutoFix = ctx.AutoFix with { FixCommandReplies = commands.Select(c => (c.ThreadId, reason)).ToArray() };
            return;
        }
        var items = new List<SelectedFixWork>();
        var pathGuard = new RepoPathGuard(ctx.RequireRepoDir());
        var manifest = ctx.Fetch.ChangedFiles.Select(RepoPath.Normalize).ToHashSet(RepoPath.PathComparer);
        foreach (var finding in ctx.Validation.AcceptedFindings.Where(f => ctx.FixThreadId is null && !f.IsDuplicate
                     && f.DedupeKey is not null && f.Anchor is not null && !f.AnchorDowngraded))
        {
            ct.ThrowIfCancellationRequested();
            if ((!options.AllowAllRules && !options.AllowedRuleIds.Contains(finding.RuleId, StringComparer.OrdinalIgnoreCase))
                || !registry.TryGet(finding.RuleId, out var fixer)) continue;
            var path = RepoPath.Normalize(finding.Anchor!.FilePath);
            var absolute = pathGuard.Resolve(path, out _);
            if (absolute is null || !manifest.Contains(path)) continue;
            string[] lines;
            try { lines = File.ReadAllLines(absolute); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            var proposal = fixer.TryPropose(new(finding, path, lines, ctx.Repository.Diff ?? DiffIndex.Parse(string.Empty)));
            if (proposal is not null)
            {
                finding.PublicationMarker = FindingPublication.Marker(ctx.RunId, pr.SourceCommitSha, finding);
                var anchor = new ThreadAnchor(finding.Anchor.FilePath, finding.Anchor.StartLine, finding.Anchor.EndLine);
                var existing = (ctx.ComparisonThreads ?? ctx.Fetch.Threads).FirstOrDefault(t => t.DedupeKey == finding.DedupeKey
                    && (t.Anchor is null || RepoPath.PathComparer.Equals(RepoPath.Normalize(t.Anchor.FilePath), RepoPath.Normalize(proposal.FilePath)))
                    && (t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending
                        || ctx.Reasoning.Collector.RegressedKeys.Contains(finding.DedupeKey!))
                    && t.Comments.Count > 0 && t.Comments[0].IsBot && t.Comments[0].AuthorId == ctx.Fetch.CurrentUser!.Id);
                items.Add(new(finding.DedupeKey!, FixOrigin.Deterministic, proposal, null, null)
                { SourceTarget = new(anchor, CommentFormatter.FormatFinding(finding, includeSuggestedFix),
                    existing?.Id, existing?.Anchor, existing?.Comments[0].Text,
                    FindingPublication.FormatUpdate(finding, includeSuggestedFix)) });
            }
        }
        var handled = await store.GetCommandedFixThreadIdsAsync(ctx.Pr, ct).ConfigureAwait(false);
        var denied = new List<(int ThreadId, string Text)>();
        foreach (var command in commands)
        {
            var path = RepoPath.Normalize(command.Anchor.FilePath);
            string? status = handled.Contains(command.ThreadId) ? "already-handled"
                : !manifest.Contains(path) || pathGuard.Resolve(path, out _) is not { } absolute || !File.Exists(absolute)
                    || (ctx.Repository.Diff?.NonReviewableFiles.ContainsKey(path) ?? false) ? "outside-diff" : null;
            if (status is not null)
            {
                denied.Add((command.ThreadId, ScribanTextTemplateRenderer.Default.Render("Comments/fix-command-status", new { Status = status })));
                continue;
            }
            var at = ctx.Fetch.Threads.Single(t => t.Id == command.ThreadId).LastNonSystemComment!.PublishedAt;
            items.Add(new($"thread-{command.ThreadId}", FixOrigin.LlmCommanded, null, command, at) { RequiresPlainDelivery = true });
        }
        ctx.AutoFix = ctx.AutoFix with { FixCommandReplies = denied };
        if (items.Count == 0) return;
        if (prepareOnly)
        {
            ctx.PreparedFixInputs = new(new(options.PublishMode, options.CommitGranularity,
                options.CommitAuthorName, options.CommitAuthorEmail, options.FixPassMaxIterations)
                { MaxAppliedFixes = options.MaxFixesPerRun }, items.ToImmutableArray());
            return;
        }
        if (store is not IFixContinuationStore checkpoints)
            throw new InvalidOperationException("AutoFix requires durable continuation storage.");
        ctx.Triage = TriageThreadsStage.ComputePlan(ctx);
        var rows = AppliedFixPersistence.BuildRows(ctx);
        var watermark = ctx.Fetch.Threads.SelectMany(t => t.Comments).Where(c => c.IsHuman)
            .Select(c => (DateTimeOffset?)c.PublishedAt).Max();
        watermark = ctx.FixCommentWatermark ?? watermark;
        var run = new ReviewRun(ctx.RunId, ctx.Pr, pr.SourceCommitSha, ctx.Classification.Kind, ctx.StartedAt,
            null, false, rows, watermark, ctx.RunKind.ToString(), ctx.SnapshotFindingObservations());
        var snapshot = new FixSourceReview(run, pr with { Description = null }, ctx.Fetch.CurrentUser!, ctx.RequireResult().Narrative,
            ctx.RequireResult().Uncertainties.ToArray(),
            ctx.Validation.AcceptedFindings.ToArray(),
            CommentFormatter.FormatSummary(ctx.RequireResult(), ctx.Fetch.WorkItems, ctx.Triage.UnansweredThreads,
                ctx.Classification.Kind, duplicateCount: ctx.Validation.AcceptedFindings.Count(f => f.IsDuplicate))
                + $"\n\n<!-- reviewforge-source:{ctx.RunId:N} -->")
            { IncludeSuggestedFix = includeSuggestedFix,
                RequiredCriteriaIds = ctx.Fetch.WorkItems.Where(item => !string.IsNullOrWhiteSpace(item.AcceptanceCriteria)).Select(item => item.Id).ToArray(),
                CommandReplies = denied.Select(reply => new FixSourceReply(reply.ThreadId, reply.Text)).ToArray(),
                UnansweredThreadIds = ctx.Triage.UnansweredThreads.ToArray(), ThreadOperations = ctx.Triage.Plan.ToArray(),
                Writes = FreezeWrites(ctx, denied), FindingTargets = FreezeFindingTargets(ctx, items, includeSuggestedFix) };
        var selection = new FixContinuationSelection(ctx.RunId, pr.SourceCommitSha,
            new(options.PublishMode, options.CommitGranularity, options.CommitAuthorName, options.CommitAuthorEmail,
                options.FixPassMaxIterations) { MaxAppliedFixes = options.MaxFixesPerRun }, items.ToImmutableArray())
            { Pr = ctx.Pr, SourceReview = snapshot };
        PublishGuardChecks.ThrowIfClaimLost(ctx, "before fix selection");
        ctx.FixContinuation = await checkpoints.CreateFixContinuationAsync(selection, ct).ConfigureAwait(false);
        PublishGuardChecks.ThrowIfClaimLost(ctx, "after fix selection");
    }

    private static Dictionary<string, FixSourceTargetIntent> FreezeFindingTargets(ReviewContext ctx, List<SelectedFixWork> items, bool includeSuggestedFix)
    {
        return ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate && f.DedupeKey is not null).ToDictionary(f => f.DedupeKey!, f =>
        {
            if (items.FirstOrDefault(i => i.Key == f.DedupeKey)?.SourceTarget is { } selected) return selected;
            f.PublicationMarker = FindingPublication.Marker(ctx.RunId, ctx.RequirePullRequest().SourceCommitSha, f);
            var existing = f.Comparison is null ? null : FindingPublication.FindUpdateTarget(ctx.ComparisonThreads ?? ctx.Fetch.Threads, f, ctx.Fetch.CurrentUser!.Id);
            var anchor = f is { Anchor: not null, AnchorDowngraded: false } ? new ThreadAnchor(f.Anchor.FilePath, f.Anchor.StartLine, f.Anchor.EndLine) : null;
            return new FixSourceTargetIntent(anchor, CommentFormatter.FormatFinding(f, includeSuggestedFix), existing?.Id,
                existing?.Anchor, existing?.Comments[0].Text, FindingPublication.FormatUpdate(f, includeSuggestedFix));
        }, StringComparer.Ordinal);
    }

    internal static FixSourceWrite[] FreezeWrites(ReviewContext ctx, List<(int ThreadId, string Text)> denied)
    {
        FixSourceWrite Freeze(string id, int threadId, string? text, ReviewThreadStatus? status)
        {
            var thread = ctx.Fetch.Threads.Single(t => t.Id == threadId);
            var root = thread.Comments.First();
            var human = thread.Comments.LastOrDefault(c => c.IsHuman);
            var body = string.IsNullOrWhiteSpace(text) ? null : CommentFormatter.WithBotPreamble(text)
                + $"\n\n<!-- reviewforge-source-write:{ctx.RunId:N}:{id}:{human?.PublishedAt.UtcTicks} -->";
            return new(id, thread.Id, thread.DedupeKey, thread.Anchor, FixSourceComment.From(root)!, FixSourceComment.From(human), body, status);
        }
        return ctx.Triage.Plan.Select((op, i) => (op, i)).Where(x => x.op.Op != TriageOp.None)
            .Select(x => Freeze($"triage-{x.i}", x.op.ThreadId, x.op.Comment, x.op.NewStatus))
            .Concat(denied.Select((reply, i) => Freeze($"command-{i}", reply.ThreadId, reply.Text, null))).ToArray();
    }
}

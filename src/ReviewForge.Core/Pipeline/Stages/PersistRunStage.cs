using System.Text.Json;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Persists review data before source effects. Only explicit drafts and resolve finish here.</summary>
public sealed class PersistRunStage(IFindingStore store, TimeProvider? clock = null,
    ILogger<PersistRunStage>? logger = null, SourcePublicationRequest? sourceRequest = null) : IReviewStage
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public string Name => "persist-run";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false);
        var frozen = ctx.FixContinuation?.Selection.SourceReview?.Run;
        if (existing is not null && (existing.Pr != ctx.Pr || existing.HeadSha != ctx.RequirePullRequest().SourceCommitSha
            || existing.Pipeline != ctx.RunKind.ToString() || frozen is not null && existing.StartedAt != frozen.StartedAt))
            throw new InvalidOperationException("Persisted source identity conflicts with the request.");
        // A non-null observation snapshot (including []) is durable data, not an empty early shell.
        if (ctx.RunKind == RunKind.Review && existing?.FindingObservations is not null)
        {
            if (sourceRequest is not null)
                ctx.SourcePublication = await store.GetSourcePublicationAsync(ctx.RunId, ct).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Source DATA has no publication authority; refusing legacy fallback.");
            return;
        }
        if (frozen is not null)
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before source data recovery");
            await store.SaveRunAsync(frozen with { StartedAt = existing?.StartedAt ?? frozen.StartedAt,
                Diagnostics = frozen.Diagnostics ?? (ctx.ResumeFixContinuation ? existing?.Diagnostics : ctx.SnapshotDiagnostics()) }, ct).ConfigureAwait(false);
            return;
        }
        var findings = ctx.RunKind == RunKind.ReviewDraft
            ? ctx.Validation.AcceptedFindings.Where(f => f.DedupeKey is not null).Select(f => new StoredFinding(
                f.DedupeKey!, f.RuleId, f.Severity, f.Title, f.Anchor?.FilePath, f.Anchor?.StartLine, null,
                FindingJson: JsonSerializer.Serialize(f, JsonOptions))).ToArray()
            : AppliedFixPersistence.BuildFinalRows(ctx, key => ctx.Published.PostedThreadIds.TryGetValue(key, out var id) ? id : null).ToArray();
        var commands = sourceRequest is null ? [] : ResolveCommandDetector.ScanFixCommands(ctx.Fetch.Threads,
            ctx.RequirePullRequest().CreatorId, ctx.Fetch.PriorRun?.LastObservedCommentAt).OrderBy(c => c.ThreadId).ToArray();
        var unhandled = commands.Where(c => !(ctx.PreparedFixInputs?.Candidates.Any(i => i.Command == c) ?? false)
            && !ctx.AutoFix.FixCommandReplies.Any(r => r.ThreadId == c.ThreadId)).ToArray();
        // Only frozen edit or plain-reply obligations can consume a command.
        if (unhandled.Length > 0)
            ctx.FixCommentWatermark = ctx.Fetch.Threads.Where(t => unhandled.Any(c => c.ThreadId == t.Id))
                .Select(t => t.LastNonSystemComment!.PublishedAt).Min().AddTicks(-1);
        var watermark = ctx.FixCommentWatermark ?? ctx.Fetch.Threads.SelectMany(t => t.Comments).Where(c => c.IsHuman)
            .Select(c => (DateTimeOffset?)c.PublishedAt).Max();
        var complete = ctx.RunKind != RunKind.Review;
        var run = new ReviewRun(ctx.RunId, ctx.Pr, ctx.RequirePullRequest().SourceCommitSha, ctx.Classification.Kind,
            existing?.StartedAt ?? ctx.StartedAt, complete ? (clock ?? TimeProvider.System).GetUtcNow() : null,
            complete, findings, watermark, ctx.RunKind.ToString(), ctx.SnapshotFindingObservations(), ctx.SnapshotDiagnostics());
        logger?.LogDebug("persist-run: saving {FindingCount} finding rows for {RunId}", findings.Length, ctx.RunId);
        if (ctx.FixContinuation is not null) PublishGuardChecks.ThrowIfClaimLost(ctx, "before source data persistence");
        if (sourceRequest is null) await store.SaveRunAsync(run, ct).ConfigureAwait(false);
        else
        {
            PublishGuardChecks.ThrowIfClaimLost(ctx, "before atomic source DATA bootstrap");
            ctx.Triage = TriageThreadsStage.ComputePlan(ctx);
            var request = sourceRequest with { Commands = commands.Select(c => new SourceCommandScope(c,
                ctx.Fetch.Threads.Single(t => t.Id == c.ThreadId).LastNonSystemComment!.AuthorId,
                ctx.Fetch.Threads.Single(t => t.Id == c.ThreadId).LastNonSystemComment!.PublishedAt)).ToArray(),
                ChangedFiles = ctx.Fetch.ChangedFiles.ToArray() };
            var snapshot = new SourcePublicationSnapshot(run with { Diagnostics = null }, ctx.RequirePullRequest() with { Description = null },
                ctx.Fetch.CurrentUser!, ctx.RequireResult().Narrative, ctx.RequireResult().Uncertainties.ToArray(),
                ctx.Fetch.WorkItems.Where(w => !string.IsNullOrWhiteSpace(w.AcceptanceCriteria)).Select(w => w.Id).ToArray(),
                SelectReviewFixesStage.FreezeWrites(ctx, ctx.AutoFix.FixCommandReplies.ToList()).Where(w =>
                    w.Root.Origin == ThreadCommentOrigin.Bot && w.Root.AuthorId == ctx.Fetch.CurrentUser!.Id
                    || w.Id.StartsWith("command-", StringComparison.Ordinal)).ToArray(), [], request, ctx.Triage.UnansweredThreads.ToArray(),
                ctx.RequireResult().RuleBookVersion, ctx.RequireResult().ReviewDepth, ctx.Fetch.ChangedFileManifest.ToArray(), ctx.PreparedFixInputs);
            ctx.SourcePublication = await store.SaveSourcePublicationDataAsync(run, SourcePublicationEnvelope.Bootstrap(snapshot), ct).ConfigureAwait(false);
        }
    }
}

using ReviewForge.Core.Editing;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Resolve.Stages;

public sealed class ApplyFixesStage(NativeReviewAgent agent, int maxIterations, ILogger<ApplyFixesStage>? logger = null) : IReviewStage
{
    public string Name => "apply-fixes";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        var resolve = ctx.RequireResolveState();
        var applied = new List<AppliedResolution>();
        var outcomes = new Dictionary<int, ResolutionOutcome>(resolve.ResolutionOutcomes);
        var details = new Dictionary<int, string>(resolve.ResolutionDetails);
        var editors = new Dictionary<int, HashLineEditor>();
        logger?.LogDebug("applying fixes: plannedFixes={FixCount}, maxIterations={MaxIterations}",
            resolve.ResolvePlan?.Fixes.Count ?? 0, maxIterations);
        var passNumber = 0;
        foreach (var fix in resolve.ResolvePlan?.Fixes ?? [])
        {
            ct.ThrowIfCancellationRequested();
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix pass on thread {fix.ThreadId}");
            var collector = new ReviewCollector();
            var pass = await agent.RunWithEditToolsAsync(
                ResolvePromptBuilder.BuildFixPrompt([fix], ctx.Fetch.WorkItems),
                collector,
                ctx.Reasoning.ContextStore,
                ctx.RequireRepoDir(),
                fix.CandidateFiles.ToHashSet(RepoPath.PathComparer),
                maxIterations,
                ct, ctx.Transcript is { } transcript ? new(transcript, Name, $"fix-{++passNumber}") : null,
                usage => ctx.RecordUsage("ApplyFixes", usage)).ConfigureAwait(false);
            var files = fix.CandidateFiles.Where(path => pass.Editor.GetSessionChange(path) is not null).ToArray();
            logger?.LogDebug("fix agent result: threadCount={ThreadCount}, completed={Completed}, changedFileCount={ChangedFileCount}",
                fix.ThreadIds.Count, collector.Done, files.Length);
            var rationale = pass.Result.Narrative.ReviewSummary?.Trim() ?? string.Empty;
            var detail = rationale.Length == 0
                ? ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new { Status = "no-rationale" }) : rationale;
            if (!collector.Done && files.Length > 0)
            {
                foreach (var file in files) pass.Editor.RevertFile(file);
                files = [];
                detail = ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new { Status = "incomplete" });
            }

            if (files.Length == 0)
            {
                ResolveTelemetry.ResolveFixesDeclined.Add(fix.ThreadIds.Count);
                foreach (var threadId in fix.ThreadIds)
                {
                    outcomes[threadId] = ResolutionOutcome.AgentDeclined;
                    details[threadId] = detail;
                }

                logger?.LogDebug("fix declined: threadCount={ThreadCount}", fix.ThreadIds.Count);
                continue;
            }

            foreach (var threadId in fix.ThreadIds)
            {
                applied.Add(new AppliedResolution(threadId, detail, files));
                outcomes[threadId] = ResolutionOutcome.Fixed;
                details[threadId] = detail;
                editors[threadId] = pass.Editor;
            }

            logger?.LogDebug("fix applied: threadCount={ThreadCount}, changedFileCount={ChangedFileCount}",
                fix.ThreadIds.Count, files.Length);
            ResolveTelemetry.ResolveFixesApplied.Add(fix.ThreadIds.Count);
        }

        resolve.AppliedResolutions = applied;
        resolve.ResolutionOutcomes = outcomes;
        resolve.ResolutionDetails = details;
        resolve.ResolutionEditors = editors;
    }
}
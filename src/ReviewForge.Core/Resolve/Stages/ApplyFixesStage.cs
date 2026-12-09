using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Reasoning;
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
        foreach (var fix in resolve.ResolvePlan?.Fixes ?? [])
        {
            ct.ThrowIfCancellationRequested();
            PublishGuardChecks.ThrowIfClaimLost(ctx, $"before fix pass on thread {fix.ThreadId}");
            var pass = await BoundedFixPass.RunAsync(agent,
                ResolvePromptBuilder.BuildFixPrompt([fix], ctx.Fetch.WorkItems),
                ctx.Reasoning.ContextStore,
                ctx.RequireRepoDir(),
                fix.CandidateFiles.ToHashSet(RepoPath.PathComparer),
                maxIterations,
                AutoFixPublishMode.CommitOnHead,
                ct,
                usage => ctx.RecordUsage("ApplyFixes", usage)).ConfigureAwait(false);
            var files = pass.Changes.Select(change => change.FilePath).ToArray();
            logger?.LogDebug("fix agent result: threadCount={ThreadCount}, incomplete={Incomplete}, changedFileCount={ChangedFileCount}",
                fix.ThreadIds.Count, pass.Incomplete, files.Length);
            var rationale = pass.Pass.Result.Narrative.ReviewSummary?.Trim() ?? string.Empty;
            var detail = rationale.Length == 0
                ? ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new { Status = "no-rationale" }) : rationale;
            if (pass.Incomplete)
            {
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
                editors[threadId] = pass.Pass.Editor;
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
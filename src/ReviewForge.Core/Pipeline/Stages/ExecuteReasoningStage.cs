using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 6: compose the active rulebook, build the prompt, and run one bounded-context agent loop.
/// Findings stream to a per-run <c>findings/{runId}.jsonl</c> file so parallel workers
/// never interleave partial lines into a shared sink.
/// </summary>
public sealed class ExecuteReasoningStage(
    NativeReviewAgent agent,
    int maxDiffChars,
    int maxDiffCharsPerFile,
    string? findingsDir = null,
    bool trivialDiffSkipEnabled = true,
    ILogger<ExecuteReasoningStage>? logger = null,
    OrgContextToolFactory? orgContext = null) : IReviewStage
{
    public string Name => "execute-reasoning";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        logger?.LogDebug("starting reasoning for {Pr}: files={FileCount}, threads={ThreadCount}, kind={Kind}",
            ctx.Pr, ctx.Fetch.ChangedFiles.Count, ctx.Fetch.Threads.Count, ctx.Classification.Kind);
        var repoDir = ctx.RequireRepoDir();
        // Direct System.IO by design — see IWorkspaceFs scope note. Findings JSONL is a
        // single-writer per-run artifact; root-file enumeration feeds rule activation only.
        using var findingsJsonl = findingsDir is null
            ? null
            : new StreamWriter(Path.Combine(findingsDir, $"{ctx.RunId:N}.jsonl"), append: true) {AutoFlush = true};
        ctx.Reasoning = ctx.Reasoning with
        {
            Collector = new ReviewCollector(
                ctx.Fetch.PriorRun?.FindingKeys, findingsJsonl, ctx.RunId, ctx.Fetch.PullRequest?.SourceCommitSha),
        };

        // Status-aware dedupe (P1-11): known keys whose live thread is Fixed/Closed
        // resurface when regressed verbatim; Active/Pending threads keep suppressing.
        // Threads were fetched at stage 1 — no extra ADO call.
        ctx.Fetch = ctx.Fetch with
        {
            ResolvedKeys = ctx.Fetch.Threads
                .Where(t => t.DedupeKey is not null
                            && t.Status is ReviewThreadStatus.Fixed or ReviewThreadStatus.Closed)
                .Select(t => t.DedupeKey!)
                .ToHashSet(StringComparer.Ordinal),
        };
        logger?.LogDebug("computed resolved finding keys for {Pr}: count={ResolvedKeyCount}", ctx.Pr, ctx.Fetch.ResolvedKeys.Count);

        foreach (var finding in HomoglyphDiffAnalyzer.Analyze(ctx.Repository.DiffText))
        {
            var key = DedupeKey.Compute(
                finding.RuleId,
                finding.Anchor?.FilePath ?? "-",
                finding.Snippet);
            if (ctx.Reasoning.Collector.IsKnown(key))
            {
                if (ctx.Reasoning.Collector.WasKnownAtStart(key))
                {
                    if (ctx.Fetch.ResolvedKeys.Contains(key) && !ctx.Reasoning.Collector.RegressedKeys.Contains(key))
                    {
                        finding.DedupeKey = key;
                        finding.IsRegression = true;
                        ctx.Reasoning.Collector.AddFinding(finding);
                        ctx.Reasoning.Collector.MarkRegressed(key);
                    }
                    else
                    {
                        finding.DedupeKey = key;
                        if (!ctx.Reasoning.Collector.RegressedKeys.Contains(key))
                            ctx.Reasoning.Collector.RecordSuppressedFinding(finding);
                        ctx.Reasoning.Collector.MarkRedetected(key);
                    }
                }

                continue;
            }

            finding.DedupeKey = key;
            ctx.Reasoning.Collector.AddFinding(finding);
        }

        logger?.LogDebug("deterministic analysis completed for {Pr}: findingCount={FindingCount}", ctx.Pr, ctx.Reasoning.Collector.Findings.Count);

        // Trivial-diff fast path: zero added reviewable lines and nothing awaiting an
        // answer → clean vote without an LLM call. The deterministic homoglyph analyzer
        // above has already run, so its findings are still recorded. Unknown reviewability
        // (stage-3 fields unset, e.g. stage unit tests) never skips.
        if (trivialDiffSkipEnabled && ctx.Repository.ReviewableFiles is { } reviewable
                                   && TrivialDiff.IsTrivial(ctx.Repository.Diff ?? DiffIndex.Parse(ctx.Repository.DiffText), ctx.Classification.PendingReplies, reviewable))
        {
            ReviewTelemetry.TrivialReviews.Add(1);
            // The synthetic result must carry the collector's findings: the homoglyph
            // analyzer ran above and downstream stages (validate/publish/summary/vote)
            // consume ctx.Reasoning.Result, not the collector.
            ctx.Reasoning = ctx.Reasoning with
            {
                Result = new ReviewResult
                {
                    Narrative = new ReviewNarrative
                    {
                        ReviewSummary = ScribanTextTemplateRenderer.Default.Render("Comments/no-reviewable-changes"),
                    },
                    Findings = ctx.Reasoning.Collector.Findings,
                    Uncertainties = ctx.Reasoning.Collector.Uncertainties,
                    ReviewDepth = "trivial diff — no agent run",
                },
            };
            logger?.LogDebug("trivial diff fast path for {Pr}: findings={FindingCount}", ctx.Pr, ctx.Reasoning.Collector.Findings.Count);
            return;
        }

        var orgTools = orgContext is null ? null : await orgContext.CreateAsync(ctx, ct);
        var rootFiles = Directory.Exists(repoDir) ? Directory.GetFiles(repoDir, "*", SearchOption.TopDirectoryOnly) : [];

        var ruleBook = agent.ComposeRuleBook(ctx.Fetch.ChangedFiles, rootFiles);
        ctx.DiagnosticRuleBookVersion = ruleBook.VersionHash;
        var prompt = PromptBuilder.Build(new PromptInput(
            Pr: ctx.RequirePullRequest(), Kind: ctx.Classification.Kind, WorkItems: ctx.Fetch.WorkItems, ChangedFiles: ctx.Fetch.ChangedFiles,
            PendingReplies: ctx.Classification.PendingReplies, DiffText: ctx.Repository.DiffText, Enrichment: null, ContextNames: ctx.Reasoning.ContextStore.Names,
            MaxDiffChars: maxDiffChars, MaxDiffCharsPerFile: maxDiffCharsPerFile,
            OrgContextSummary: orgTools is null ? null : $"Organization context: {ctx.OrgManifest!.Entries.Count(e => e.State is OrgSyncState.Synced or OrgSyncState.Stale && e.HeadSha is not null && !e.RepositoryId.Equals(ctx.Pr.RepositoryId, StringComparison.OrdinalIgnoreCase))} repositories, manifest snapshot at {ctx.OrgManifest.GeneratedAt:O}"));
        logger?.LogDebug("calling reasoning agent for {Pr}: tier={Tier}, rootFileCount={RootFileCount}, contextCount={ContextCount}",
            ctx.Pr, ctx.Classification.Kind == ReviewKind.FollowUp ? ChatTier.Fast : ChatTier.Full, rootFiles.Length,
            ctx.Reasoning.ContextStore.Names.Count);
        ctx.Reasoning = ctx.Reasoning with
        {
            Result = await agent.RunAsync(new AgentRunRequest(
                prompt, ctx.Reasoning.Collector, ctx.Reasoning.ContextStore, repoDir, ToolProfile.Review,
                ruleBook, ctx.Fetch.ChangedFiles.ToHashSet(RepoPath.PathComparer), ctx.Repository.Diff, ctx.Repository.DiffText,
                ctx.Fetch.ResolvedKeys, Tier: ctx.Classification.Kind == ReviewKind.FollowUp ? ChatTier.Fast : ChatTier.Full,
                UsageRecorded: usage => ctx.RecordUsage("ExecuteReasoning", usage), OrgTools: orgTools), ct),
        };
        if (ctx.Reasoning.Result is { } result) ctx.OrgContextUsage.CaptureCitations(result);
        logger?.LogDebug("reasoning agent completed for {Pr}: findings={FindingCount}", ctx.Pr, ctx.Reasoning.Result?.Findings.Count ?? 0);
    }
}
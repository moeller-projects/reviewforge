using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>
/// Stage 7.1: independent, bounded adversarial verification on the Fast tier with read-only
/// repository tools. Ordinary reviews fail open; drafts fail on verifier
/// errors but retain abstentions as unverified. The verifier may only remove findings or
/// their suggestions and annotate retained issues with likelihood, never add findings or rewrite claims.
/// </summary>
/// <remarks>
/// FindingVerificationEvidence owns this stage's existing read-only checkout IO exception
/// (see the IWorkspaceFs scope note). Its cached slices use <paramref name="lineReader"/>,
/// RepoPathGuard containment and PromptText.Clean before crossing the prompt boundary.
/// </remarks>
public sealed class VerifyFindingsStage(
    NativeReviewAgent agent,
    VerifyFindingsOptions options,
    ILogger<VerifyFindingsStage>? logger = null,
    Func<string, string[]>? lineReader = null) : IReviewStage
{
    private readonly FindingVerificationEvidence _Evidence = new(lineReader, logger);

    public string Name => "verify-findings";


    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        ctx.SnapshotFindingObservations();
        foreach (var finding in ctx.Validation.AcceptedFindings)
            ctx.ObserveVerification(finding,
                IsDeterministic(finding) ? FindingVerificationStatus.Deterministic : FindingVerificationStatus.Unverified,
                IsDeterministic(finding) ? "deterministic-rule" : "not-run",
                IsDeterministic(finding) ? "homoglyph-analyzer" : "none");
        try
        {
            await VerifyAsync(ctx, ct).ConfigureAwait(false);
        }
        catch
        {
            // Includes host cancellation and prompt/file failures: preserve evidence before rethrow.
            var unfinished = ctx.SnapshotFindingObservations()
                .Where(o => o.Verification == FindingVerificationStatus.Unverified && o.VerificationReason == "not-run")
                .Select(o => o.DedupeKey).ToHashSet(StringComparer.Ordinal);
            foreach (var finding in ctx.Validation.AcceptedFindings.Where(f => unfinished.Contains(f.DedupeKey)))
                ctx.ObserveVerification(finding, FindingVerificationStatus.Failed, "verification-interrupted", FindingVerificationVerdicts.Provenance);
            throw;
        }
    }

    private static bool IsDeterministic(RichFinding finding) => finding.RuleId.StartsWith("homoglyph/", StringComparison.Ordinal);

    private static void Observe(ReviewContext ctx, IEnumerable<RichFinding> findings, FindingVerificationStatus status,
        string reason, string provenance = "verification-policy")
    {
        foreach (var finding in findings)
            ctx.ObserveVerification(finding, status, reason, provenance);
    }

    private async Task VerifyAsync(ReviewContext ctx, CancellationToken ct)
    {
        var modelFindings = ctx.Validation.AcceptedFindings.Where(f => !IsDeterministic(f)).ToList();
        if (!options.Enabled || ctx.Validation.AcceptedFindings.Count == 0)
        {
            Observe(ctx, modelFindings, FindingVerificationStatus.Unverified, "disabled");
            logger?.LogDebug("finding verification skipped for {Pr}: enabled={Enabled}, accepted={AcceptedCount}",
                ctx.Pr, options.Enabled, ctx.Validation.AcceptedFindings.Count);
            return;
        }

        if (ctx.Reasoning.Result?.ReviewDepth == "trivial diff — no agent run")
        {
            Observe(ctx, modelFindings, FindingVerificationStatus.Unverified, "trivial-diff");
            logger?.LogDebug("finding verification skipped for {Pr}: trivial diff", ctx.Pr);
            return;
        }

        // Deterministic findings (homoglyph/*) need no model challenge.
        var candidates = ctx.Validation.AcceptedFindings
            .Where(f => !f.RuleId.StartsWith("homoglyph/", StringComparison.Ordinal))
            .OrderByDescending(SeverityRank) // critical/high verified first
            .ToList();
        var strictDraft = ctx.RunKind == RunKind.ReviewDraft;
        if (candidates.Count == 0)
        {
            logger?.LogDebug("finding verification skipped for {Pr}: no model candidates, accepted={AcceptedCount}",
                ctx.Pr, ctx.Validation.AcceptedFindings.Count);
            return;
        }

        var repoDir = ctx.RequireRepoDir();
        var submission = _Evidence.Prepare(candidates, repoDir, options.ContextLines, ctx.Reasoning.RuleBook);
        foreach (var skipped in submission.Skipped)
            Observe(ctx, candidates.Where(f => f.DedupeKey == skipped.Key), FindingVerificationStatus.Unverified, skipped.Reason);
        if (strictDraft && submission.Skipped.Count > 0)
        {
            Observe(ctx, candidates.Where(f => submission.SubmittedKeys.Contains(f.DedupeKey)),
                FindingVerificationStatus.Unverified, "strict-verification-abort");
            throw new InvalidOperationException("review draft findings lack usable verifier context");
        }
        candidates = candidates.Where(f => submission.SubmittedKeys.Contains(f.DedupeKey)).ToList();
        var prompt = submission.Text;
        if (candidates.Count == 0) return;
        logger?.LogDebug("starting finding verification for {Pr}: candidates={CandidateCount}",
            ctx.Pr, candidates.Count);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict> verdicts;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            verdicts = await agent.RunVerificationAsync(prompt, ctx.Reasoning.ContextStore, repoDir, options,
                ctx.Fetch.ChangedFiles.ToHashSet(RepoPath.PathComparer), ctx.Repository.Diff, ctx.Repository.DiffText, timeout.Token,
                usage => ctx.RecordUsage("VerifyFindings", usage),
                new(ctx.RunId, ctx.RunKind, AgentTraceStage.VerifyFindings)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            FindingsTelemetry.FindingsVerifierFailures.Add(
                1, new TagList {{ReviewForgeTelemetry.TagReason, ex.GetType().Name}});
            Observe(ctx, candidates, FindingVerificationStatus.Failed,
                ex is FormatException ? "malformed-response" : "verifier-request-failed", FindingVerificationVerdicts.Provenance);
            if (strictDraft)
            {
                logger?.LogWarning(ex, "review draft finding verification failed");
                throw new InvalidOperationException("review draft finding verification failed", ex);
            }

            logger?.LogWarning(ex, "findings verifier failed — keeping all findings (fail-open)");
            return; // host shutdown cancellation still throws
        }
        finally
        {
            FindingsTelemetry.FindingsVerifierDurationMilliseconds.Record(stopwatch.ElapsedMilliseconds);
        }

        FindingVerificationVerdicts.Observe(ctx, candidates, verdicts);
        if (strictDraft && candidates.Any(f => f.DedupeKey is null || !verdicts.ContainsKey(f.DedupeKey)))
            throw new InvalidOperationException("review draft verifier omitted one or more finding verdicts");

        FindingVerificationVerdicts.Apply(ctx, candidates, verdicts, logger);
    }

    private static int SeverityRank(RichFinding finding) => finding.Severity.ToLowerInvariant() switch
    {
        "critical" => 5,
        "high" => 4,
        "medium" => 3,
        "low" => 2,
        "info" => 1,
        _ => 0,
    };
}

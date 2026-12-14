using System.Diagnostics;
using System.Text;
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
/// Direct System.IO by design — same exception as RepoReadTools/ValidateFindingsStage
/// (see the IWorkspaceFs scope note). File slices are read via <paramref name="lineReader"/>,
/// guarded by <see cref="RepoPathGuard"/>, and cleaned with
/// <see cref="PromptText.Clean"/> before crossing the prompt boundary.
/// </remarks>
public sealed class VerifyFindingsStage(
    NativeReviewAgent agent,
    VerifyFindingsOptions options,
    ILogger<VerifyFindingsStage>? logger = null,
    Func<string, string[]>? lineReader = null) : IReviewStage
{
    private const string VerifierProvenance = "read-only-verifier/fast";
    private readonly Func<string, string[]> _LineReader = lineReader ?? File.ReadAllLines;
    private readonly Dictionary<string, string[]?> _FileCache = new(StringComparer.Ordinal);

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
                ctx.ObserveVerification(finding, FindingVerificationStatus.Failed, "verification-interrupted", VerifierProvenance);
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
        var allCandidates = ctx.Validation.AcceptedFindings
            .Where(f => !f.RuleId.StartsWith("homoglyph/", StringComparison.Ordinal))
            .OrderByDescending(SeverityRank) // critical/high verified first
            .ToList();
        var strictDraft = ctx.RunKind == RunKind.ReviewDraft;
        if (strictDraft && allCandidates.Count > options.MaxFindings)
        {
            Observe(ctx, allCandidates, FindingVerificationStatus.Unverified, "finding-cap");
            throw new InvalidOperationException(
                $"review draft has {allCandidates.Count} findings to verify, exceeding VerifyFindings:MaxFindings ({options.MaxFindings})");
        }
        var candidates = allCandidates.Take(options.MaxFindings).ToList();
        Observe(ctx, allCandidates.Skip(options.MaxFindings), FindingVerificationStatus.Unverified, "finding-cap");
        if (candidates.Count == 0)
        {
            logger?.LogDebug("finding verification skipped for {Pr}: no model candidates, accepted={AcceptedCount}",
                ctx.Pr, ctx.Validation.AcceptedFindings.Count);
            return;
        }

        var repoDir = ctx.RequireRepoDir();
        var pathGuard = new RepoPathGuard(repoDir);
        var submission = FindingsVerifierPrompt.Build(
            candidates, anchor => Slice(pathGuard, anchor, options.ContextLines), options.MaxPromptChars,
            ruleBook: ctx.Reasoning.RuleBook);
        foreach (var skipped in submission.Skipped)
            Observe(ctx, candidates.Where(f => f.DedupeKey == skipped.Key), FindingVerificationStatus.Unverified, skipped.Reason);
        if (strictDraft && submission.Skipped.Count > 0)
        {
            Observe(ctx, candidates.Where(f => submission.SubmittedKeys.Contains(f.DedupeKey)),
                FindingVerificationStatus.Unverified, "strict-verification-abort");
            throw new InvalidOperationException("review draft findings lack usable verifier context or exceed the prompt budget");
        }
        candidates = candidates.Where(f => submission.SubmittedKeys.Contains(f.DedupeKey)).ToList();
        var prompt = submission.Text;
        if (candidates.Count == 0) return;
        logger?.LogDebug("starting finding verification for {Pr}: candidates={CandidateCount}, maxPromptChars={MaxPromptChars}",
            ctx.Pr, candidates.Count, options.MaxPromptChars);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));

        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict> verdicts;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            verdicts = await agent.RunVerificationAsync(prompt, ctx.Reasoning.ContextStore, repoDir, options,
                ctx.Fetch.ChangedFiles.ToHashSet(RepoPath.PathComparer), ctx.Repository.Diff, ctx.Repository.DiffText, timeout.Token,
                usage => ctx.RecordUsage("VerifyFindings", usage)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            FindingsTelemetry.FindingsVerifierFailures.Add(
                1, new TagList {{ReviewForgeTelemetry.TagReason, ex.GetType().Name}});
            Observe(ctx, candidates, FindingVerificationStatus.Failed,
                ex is FormatException ? "malformed-response" : "verifier-request-failed", VerifierProvenance);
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

        foreach (var finding in candidates)
        {
            if (finding.DedupeKey is { } key && verdicts.TryGetValue(key, out var verdict))
                ctx.ObserveVerification(finding,
                    verdict.Issue switch
                    {
                        FindingsVerifierPrompt.IssueVerdict.Confirmed => FindingVerificationStatus.Confirmed,
                        FindingsVerifierPrompt.IssueVerdict.Rejected => FindingVerificationStatus.Rejected,
                        _ => FindingVerificationStatus.Unverified,
                    },
                    verdict.Issue == FindingsVerifierPrompt.IssueVerdict.InsufficientContext ? "insufficient-context" : verdict.Reason,
                    VerifierProvenance,
                    verdict.Issue == FindingsVerifierPrompt.IssueVerdict.InsufficientContext ? verdict.Reason : null,
                    verdict.Likelihood,
                    verdict.Trigger);
            else
                Observe(ctx, [finding], FindingVerificationStatus.Unverified, "missing-verdict", VerifierProvenance);
        }
        if (strictDraft && candidates.Any(f => f.DedupeKey is null || !verdicts.ContainsKey(f.DedupeKey)))
            throw new InvalidOperationException("review draft verifier omitted one or more finding verdicts");

        // Only submitted candidates may be subtracted. Ignore invented keys and verdicts
        // for deterministic, capped or prompt-omitted findings.
        var rejected = candidates
            .Where(f => f.DedupeKey is { } k
                        && verdicts.TryGetValue(k, out var v)
                        && v.Issue == FindingsVerifierPrompt.IssueVerdict.Rejected)
            .ToList();
        foreach (var finding in rejected)
        {
            FindingsTelemetry.FindingsVerifierRejected.Add(
                1, new TagList {{"rule", finding.RuleId}});
            logger?.LogInformation("finding {Key} rejected by verifier", finding.DedupeKey);
        }

        var rejectedSuggestions = candidates
            .Where(f => f.DedupeKey is { } k && verdicts.TryGetValue(k, out var v)
                        && v.Issue == FindingsVerifierPrompt.IssueVerdict.Confirmed && v.SuggestionRejected)
            .ToHashSet();
        var grades = candidates.Where(f => f.DedupeKey is { } k
                && verdicts.TryGetValue(k, out var v) && v.Issue != FindingsVerifierPrompt.IssueVerdict.Rejected)
            .ToDictionary(f => f.DedupeKey!, f => verdicts[f.DedupeKey!], StringComparer.Ordinal);
        foreach (var finding in candidates.Where(f => f.DedupeKey is { } k && grades.ContainsKey(k)))
        {
            var grade = grades[finding.DedupeKey!];
            FindingsTelemetry.FindingsLikelihood.Add(1, new TagList
            {
                { "likelihood", grade.Likelihood.ToString().ToLowerInvariant() }, { "rule", finding.RuleId },
            });
        }
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings = ctx.Validation.AcceptedFindings.Except(rejected)
                .Select(f => rejectedSuggestions.Contains(f) ? f with { Suggestion = null } : f)
                .Select(f => f.DedupeKey is { } k && grades.TryGetValue(k, out var grade)
                    && (f.Likelihood != grade.Likelihood || f.Trigger != grade.Trigger)
                    ? f with { Likelihood = grade.Likelihood, Trigger = grade.Trigger } : f).ToList(),
        };
        logger?.LogDebug("finding verification completed for {Pr}: rejected={RejectedCount}, remaining={RemainingCount}",
            ctx.Pr, rejected.Count, ctx.Validation.AcceptedFindings.Count);
    }

    /// <summary>Numbered file slice of ±<paramref name="contextLines"/> around the anchor,
    /// anchor lines marked "&gt;&gt;". Null when the file is missing, unreadable, or escapes
    /// the checkout — the candidate is then skipped, never verified from its claim alone.</summary>
    private string? Slice(RepoPathGuard pathGuard, FindingAnchor anchor, int contextLines)
    {
        if (anchor.StartLine < 1 || anchor.EndLine < anchor.StartLine) return null;
        // Starting evidence follows the same containment and credential-deny policy as agent reads.
        var path = pathGuard.Resolve(anchor.FilePath, out _);
        if (path is null || !File.Exists(path))
        {
            return null;
        }

        if (!_FileCache.TryGetValue(path, out var lines))
        {
            try
            {
                lines = _LineReader(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "could not read {Path} for findings verification", path);
                lines = null;
            }

            _FileCache[path] = lines;
        }

        if (lines is null || anchor.EndLine > lines.Length)
        {
            return null;
        }

        var from = Math.Max(1, anchor.StartLine - contextLines);
        var to = Math.Min(lines.Length, anchor.EndLine + contextLines);
        var hasContent = false;
        var sb = new StringBuilder();
        for (var lineNo = from; lineNo <= to; lineNo++)
        {
            var line = PromptText.Clean(lines[lineNo - 1]);
            hasContent |= !string.IsNullOrWhiteSpace(line);
            var marker = lineNo >= anchor.StartLine && lineNo <= anchor.EndLine ? ">>" : "  ";
            sb.Append(marker).Append(' ').Append(lineNo).Append(": ").AppendLine(line);
        }

        return hasContent ? sb.ToString() : null;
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

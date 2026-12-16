using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Records verdict evidence before policy checks, then applies only submitted decisions.</summary>
internal static class FindingVerificationVerdicts
{
    internal const string Provenance = "read-only-verifier/fast";

    internal static void Observe(ReviewContext ctx, IReadOnlyList<RichFinding> candidates,
        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict> verdicts)
    {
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
                    Provenance,
                    verdict.Issue == FindingsVerifierPrompt.IssueVerdict.InsufficientContext ? verdict.Reason : null,
                    verdict.Likelihood,
                    verdict.Trigger);
            else
                ctx.ObserveVerification(finding, FindingVerificationStatus.Unverified, "missing-verdict", Provenance);
        }
    }

    internal static void Apply(ReviewContext ctx, IReadOnlyList<RichFinding> candidates,
        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict> verdicts, ILogger<VerifyFindingsStage>? logger)
    {
        // Only submitted candidates may be subtracted. Ignore invented keys and verdicts
        // for deterministic or context-unavailable findings.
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
}

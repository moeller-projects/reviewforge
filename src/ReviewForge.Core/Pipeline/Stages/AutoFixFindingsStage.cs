using System.Diagnostics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Creates bounded deterministic suggestion proposals for authorized findings.</summary>
/// <remarks>
/// Reads are contained by <see cref="RepoPathGuard"/>. This stage never edits the review checkout;
/// the author applies any published suggestion.
/// </remarks>
public sealed class AutoFixFindingsStage(
    FindingFixerRegistry registry,
    AutoFixOptions options,
    ILogger<AutoFixFindingsStage> logger,
    Func<string, string[]>? lineReader = null) : IReviewStage
{
    private readonly Func<string, string[]> _LineReader = lineReader ?? File.ReadAllLines;

    public string Name => "auto-fix-findings";

    public Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        if (!options.Enabled) return Task.CompletedTask;

        var pr = ctx.RequirePullRequest();
        if (options.AllowedAuthors.Length == 0
            || !options.AllowedAuthors.Any(author => string.Equals(author, pr.CreatorId, StringComparison.OrdinalIgnoreCase)))
            return Task.CompletedTask;

        var ruleIds = options.AllowAllRules ? registry.RegisteredRuleIds : options.AllowedRuleIds;
        var eligible = ruleIds
            .Where(id => registry.TryGet(id, out _))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (eligible.Count == 0) return Task.CompletedTask;

        var guard = new RepoPathGuard(ctx.RequireRepoDir());
        var applied = new List<AppliedFix>();
        foreach (var finding in ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate))
        {
            ct.ThrowIfCancellationRequested();
            if (applied.Count >= options.MaxFixesPerRun) break;
            if (finding.DedupeKey is null || finding.Anchor is null || finding.AnchorDowngraded
                || !eligible.Contains(finding.RuleId) || !registry.TryGet(finding.RuleId, out var fixer))
                continue;

            var path = RepoPath.Normalize(finding.Anchor.FilePath);
            var resolved = guard.Resolve(path, out var guardError);
            if (resolved is null)
            {
                AutoFixTelemetry.DeterministicGuardSkipped.Add(1);
                logger.LogWarning("auto-fix deterministic: skipping {File} — {Reason}", path, guardError);
                continue;
            }

            string[] lines;
            try
            {
                lines = _LineReader(resolved);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "auto-fix: could not read {Path} for rule {Rule}", path, finding.RuleId);
                continue;
            }

            var proposal = fixer.TryPropose(
                new FixContext(finding, path, lines, ctx.Repository.Diff ?? DiffIndex.Parse(string.Empty)));
            if (proposal is null)
            {
                logger.LogInformation("auto-fix: fixer for {Rule} declined finding {Key}", finding.RuleId, finding.DedupeKey);
                AutoFixTelemetry.FixesDeclined.Add(1,
                    new TagList {{"origin", "deterministic"}, {"rule", finding.RuleId}});
                continue;
            }

            var fix = new AppliedFix(finding.DedupeKey, proposal);
            finding.AppliedFix = fix;
            applied.Add(fix);
        }

        ctx.AutoFix = ctx.AutoFix with {AppliedFixes = applied};
        return Task.CompletedTask;
    }
}

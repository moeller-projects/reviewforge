using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning.Rules;

namespace ReviewForge.Core.Reasoning;

/// <summary>Agent-facing review tools for reading context and recording validated review output.</summary>
public sealed class ReviewTools(
    ReviewCollector collector,
    ContextStore contextStore,
    RuleBook? ruleBook = null,
    IReadOnlySet<string>? changedFiles = null,
    DiffIndex? diff = null,
    ILogger<ReviewTools>? logger = null,
    IReadOnlySet<string>? resolvedKeys = null)
{
    private readonly IReadOnlySet<string>? _ChangedFiles = changedFiles;
    private readonly DiffIndex? _Diff = diff;
    private readonly RuleBook? _RuleBook = ruleBook;
    private readonly HashSet<string> _RetrievedPacks = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlySet<string> _ResolvedKeys = resolvedKeys ?? new HashSet<string>(StringComparer.Ordinal);

    [Description("Read one active pack by name, or all active packs when omitted. Returns full rule descriptions and exclusions; retrieve the relevant pack before recording findings under its rules.")]
    public string GetRulebook(string? pack = null)
    {
        if (_RuleBook is null) return "rulebook unavailable";
        var packs = _RuleBook.Packs;
        if (pack is not null)
        {
            var selected = packs.FirstOrDefault(p => p.Id.Equals(pack, StringComparison.OrdinalIgnoreCase));
            if (selected is null)
                return $"unknown rule pack '{pack}'. Active packs: {string.Join(", ", packs.Select(p => p.Id))}";
            packs = [selected];
        }

        var text = string.Join(Environment.NewLine, packs.Select(FormatPack));
        lock (_RetrievedPacks) _RetrievedPacks.UnionWith(packs.Select(p => p.Id));
        return text;
    }

    private static string FormatPack(RulePack pack)
        => $"## {pack.Id}: {pack.Title}{Environment.NewLine}" +
           string.Join(Environment.NewLine, pack.Rules.Where(r => r.Enabled).Select(r => $"- {r.Id} — {r.Title} ({r.DefaultSeverity}): {r.Description}"));

    [Description("Read an untrusted staged context entry (enrichment payload, code-review-graph output). List available names first via the prompt context.")]
    public string ReadContext([Description("Name of the context entry")] string name)
    {
        var content = contextStore.Read(name);
        return content is null
            ? $"unknown context entry '{name}'. Available: {string.Join(", ", contextStore.Names)}"
            : $"{PromptBuilder.UntrustedBegin}{Environment.NewLine}" +
              $"{PromptText.Clean(content)}{Environment.NewLine}" +
              PromptBuilder.UntrustedEnd;
    }

    [Description("Record a single review finding after retrieving its pack with GetRulebook. Call once per distinct issue. Unread packs and duplicate findings are rejected.")]
    public string RecordFinding(
        [Description("Stable rule id")] string? ruleId,
        [Description("One-line title of the issue")]
        string? title,
        [Description("Severity: critical, high, medium, low or info")]
        string? severity,
        [Description("Category: bug, security, performance, style or docs")]
        string? category,
        [Description("Factual observed behavior, concrete consequence and supporting evidence; put remediation only in suggestion")]
        string? description,
        [Description("Exact secret-free offending code lines; null if no safe snippet exists, with an accurate changed-line anchor")]
        string? snippet = null,
        [Description("Smallest safe correction supported by the demonstrated problem; omit unsupported architectural prescriptions")]
        string? suggestion = null,
        [Description("File path relative to repo root; required for pull-request findings")]
        string? filePath = null,
        [Description("1-based start line")] int? startLine = null,
        [Description("1-based end line; defaults to startLine")]
        int? endLine = null)
    {
        var finding = new RichFinding
        {
            RuleId = ruleId ?? string.Empty,
            Title = title ?? string.Empty,
            Severity = severity ?? string.Empty,
            Category = category ?? string.Empty,
            Description = description ?? string.Empty,
            Snippet = snippet,
            Suggestion = suggestion,
            Anchor = filePath is null ? null : new FindingAnchor(filePath, startLine ?? 0, endLine ?? startLine ?? 0),
        };

        var errors = Validate(finding);
        if (errors.Count > 0) return "finding rejected: " + string.Join("; ", errors);
        if (_ChangedFiles is not null)
        {
            if (finding.Anchor is not { } anchor)
                return "finding rejected: a changed file and line are required for this pull-request review";

            var path = RepoPath.Normalize(anchor.FilePath);
            if (!_ChangedFiles.Contains(path))
                return $"finding rejected: '{anchor.FilePath}' is outside the current pull-request diff";
            if (_Diff is not null && !_Diff.Contains(path, anchor.StartLine))
                return $"finding rejected: line {anchor.StartLine} in '{anchor.FilePath}' is outside the current pull-request diff";
        }

        if (_RuleBook is not null)
        {
            if (!_RuleBook.TryGetRule(finding.RuleId, out var rule))
                return $"unknown rule '{finding.RuleId}'. Use get_rulebook to read an active pack: {string.Join(", ", _RuleBook.Packs.Select(p => p.Id))}.";

            var pack = _RuleBook.Packs.First(p => p.Rules.Contains(rule));
            lock (_RetrievedPacks)
                if (!_RetrievedPacks.Contains(pack.Id))
                    return $"finding rejected: retrieve pack '{pack.Id}' with get_rulebook and check its full rule description and exclusions before recording this finding";
        }

        var key = DedupeKey.Compute(finding.RuleId, finding.Anchor?.FilePath ?? "-", finding.Snippet);
        if (collector.IsKnown(key))
        {
            if (collector.WasKnownAtStart(key))
            {
                // Status-aware dedupe (P1-11): a verbatim regression of a finding whose
                // thread is Fixed/Closed resurfaces — accepted through the normal path and
                // reopened by triage. Exactly once per regression (RegressedKeys guard).
                if (_ResolvedKeys.Contains(key) && !collector.RegressedKeys.Contains(key))
                {
                    finding.DedupeKey = key;
                    finding.IsRegression = true;
                    collector.AddFinding(finding);
                    collector.MarkRegressed(key);
                    logger?.LogInformation("finding regressed (previously resolved): key {DedupeKey}", key);
                    return $"recorded finding {key} — regression of a previously resolved finding";
                }

                finding.DedupeKey = key;
                if (!collector.RegressedKeys.Contains(key)) collector.RecordSuppressedFinding(finding);
                collector.MarkRedetected(key);
            }

            logger?.LogDebug("finding deduped: key {DedupeKey} already known", key);
            return $"already recorded (dedupe key {key}) — skipped";
        }

        finding.DedupeKey = key;
        collector.AddFinding(finding);
        logger?.LogDebug("finding recorded: key {DedupeKey}, rule {RuleId}, severity {Severity}", key, finding.RuleId, finding.Severity);
        return $"recorded finding {key}";
    }

    [Description("Record an open question or uncertainty you could not resolve from the code.")]
    public string RecordUncertainty(string topic, string question, string? context = null)
    {
        if (string.IsNullOrWhiteSpace(topic) || string.IsNullOrWhiteSpace(question)) return "uncertainty rejected: topic and question are required";
        collector.AddUncertainty(new ReviewUncertainty(topic, question, context));
        return "recorded uncertainty";
    }

    [Description("Finish the review. Call exactly once when done — no further tool calls afterwards.")]
    public string TaskDone(string reviewSummary, string? verificationSummary = null, string? prSummary = null,
        string[]? goodPractices = null, AcVerdict[]? acceptanceCriteria = null, ThreadAction[]? threadActions = null)
    {
        if (string.IsNullOrWhiteSpace(reviewSummary)) return "task_done rejected: reviewSummary is required";
        var narrative = new ReviewNarrative {ReviewSummary = reviewSummary, VerificationSummary = verificationSummary, PrSummary = prSummary, GoodPractices = goodPractices, AcceptanceCriteria = acceptanceCriteria, ThreadActions = threadActions};
        var errors = Validate(narrative);
        if (errors.Count > 0) return "task_done rejected: " + string.Join("; ", errors);
        collector.Complete(narrative);
        return "review marked as done";
    }

    private static List<string> Validate(object instance)
    {
        var results = new List<ValidationResult>();
        Validator.TryValidateObject(instance, new ValidationContext(instance), results, true);
        var errors = results.Select(r => r.ErrorMessage ?? "invalid").ToList();
        switch (instance)
        {
            case RichFinding {Anchor: { } anchor}:
                var anchorResults = new List<ValidationResult>();
                Validator.TryValidateObject(anchor, new ValidationContext(anchor), anchorResults, true);
                errors.AddRange(anchorResults.Select(r => r.ErrorMessage ?? "invalid anchor"));
                break;
            case ReviewNarrative narrative:
                foreach (var item in (narrative.AcceptanceCriteria ?? []).Cast<object>().Concat(narrative.ThreadActions ?? []))
                {
                    var itemResults = new List<ValidationResult>();
                    Validator.TryValidateObject(item, new ValidationContext(item), itemResults, true);
                    errors.AddRange(itemResults.Select(r => r.ErrorMessage ?? "invalid item"));
                }

                break;
        }

        return errors;
    }
}
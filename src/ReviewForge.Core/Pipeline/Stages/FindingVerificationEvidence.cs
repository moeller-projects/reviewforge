using System.Text;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Builds starting evidence from guarded, sanitized checkout slices.</summary>
/// <remarks>
/// Part of VerifyFindingsStage's existing read-only checkout IO exception (IWorkspaceFs scope
/// note), not a new filesystem adapter. The injected reader and file cache live with the stage.
/// </remarks>
internal sealed class FindingVerificationEvidence(
    Func<string, string[]>? lineReader,
    ILogger<VerifyFindingsStage>? logger)
{
    private readonly Func<string, string[]> _LineReader = lineReader ?? File.ReadAllLines;
    private readonly Dictionary<string, string[]?> _FileCache = new(StringComparer.Ordinal);

    internal FindingsVerifierPrompt.BuildResult Prepare(IReadOnlyList<RichFinding> candidates,
        string repoDir, int contextLines, RuleBook? ruleBook)
    {
        var pathGuard = new RepoPathGuard(repoDir);
        return FindingsVerifierPrompt.Build(candidates, anchor => Slice(pathGuard, anchor, contextLines),
            ruleBook: ruleBook);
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
}

using System.Text.RegularExpressions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;

namespace ReviewForge.Testing;

/// <summary>Deterministic single-line fixer for pipeline tests. Declines multi-line anchors,
/// out-of-range anchors and lines the rewrite leaves unchanged.</summary>
public sealed class LineRewriteFixer(string ruleId, Func<string, string?> rewrite) : IFindingFixer
{
    public string RuleId { get; } = ruleId;

    public FixProposal? TryPropose(FixContext context)
    {
        if (context.Finding.Anchor is not { } anchor || anchor.StartLine != anchor.EndLine) return null;
        var index = anchor.StartLine - 1;
        if (index < 0 || index >= context.FileLines.Length) return null;
        var original = context.FileLines[index];
        var replacement = rewrite(original);
        return replacement is null || replacement == original
            ? null
            : new FixProposal(context.FilePath, anchor.StartLine, anchor.EndLine, replacement, $"test rewrite ({RuleId})");
    }

    /// <summary>Rewrites a simple <c>echo $name</c> line to <c>echo \"$name\"</c>.</summary>
    public static LineRewriteFixer QuoteShellVariables() =>
        new("bash.unquoted-vars", line =>
        {
            var match = Regex.Match(line, @"^(?<prefix>\s*echo )\$(?<name>\w+)$");
            return match.Success
                ? $"{match.Groups["prefix"].Value}\"${match.Groups["name"].Value}\""
                : null;
        });

    /// <summary>Rewrites the leading <c>ADD</c> directive to <c>COPY</c>.</summary>
    public static LineRewriteFixer AddToCopy() =>
        new("docker.add-vs-copy", line => line.TrimStart().StartsWith("ADD ", StringComparison.Ordinal)
            ? Regex.Replace(line, @"^(\s*)ADD ", "$1COPY ")
            : null);
}

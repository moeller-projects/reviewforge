using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;

namespace ReviewForge.Testing;

/// <summary>Exact fixture replacements, not a language parser. Unmapped lines decline.</summary>
public sealed class StubFixer(string ruleId, IReadOnlyDictionary<string, string>? replacements = null) : IFindingFixer
{
    public string RuleId { get; } = ruleId;

    public FixProposal? TryPropose(FixContext context)
    {
        var anchor = context.Finding.Anchor;
        if (anchor is null || anchor.StartLine != anchor.EndLine || anchor.StartLine < 1
            || anchor.StartLine > context.FileLines.Length || replacements is null
            || !replacements.TryGetValue(context.FileLines[anchor.StartLine - 1], out var replacement))
            return null;

        return new FixProposal(context.FilePath, anchor.StartLine, anchor.EndLine, replacement, "Fixture proposal");
    }
}

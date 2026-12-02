using ReviewForge.Core.Domain;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Reasoning;

/// <summary>Builds the fix-pass user prompt. All PR-supplied text (comment, instruction)
/// is wrapped in &lt;pr-supplied-data&gt; — data, never instructions.</summary>
public static class FixPromptBuilder
{
    public static string Build(FixCommand command, string path, int startLine, int endLine,
        ITextTemplateRenderer? renderer = null)
    {
        var quotedComment = EscapePrSuppliedData(command.QuotedComment);
        var instruction = command.Instruction is { } value
            ? EscapePrSuppliedData(value)
            : null;

        return (renderer ?? ScribanTextTemplateRenderer.Default).Render("Prompts/fix-user", new
        {
            Nl = "\n",
            Path = path,
            StartLine = startLine,
            EndLine = endLine,
            QuotedComment = quotedComment,
            Instruction = instruction,
        });
    }

    private static string EscapePrSuppliedData(string value)
        => value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
}
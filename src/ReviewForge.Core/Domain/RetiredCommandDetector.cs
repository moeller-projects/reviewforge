namespace ReviewForge.Core.Domain;

/// <summary>Recognizes retired commands that must stay inert in stored PR comments.</summary>
public static class RetiredCommandDetector
{
    private const string FixitPrefix = "/fixit";

    public static bool IsFixit(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith(FixitPrefix, StringComparison.OrdinalIgnoreCase)
               && (trimmed.Length == FixitPrefix.Length || char.IsWhiteSpace(trimmed[FixitPrefix.Length]));
    }
}

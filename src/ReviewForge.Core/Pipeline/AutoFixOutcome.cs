using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Pipeline;

/// <summary>Deterministic suggestions prepared for publication.</summary>
public sealed record AutoFixOutcome
{
    public IReadOnlyList<AppliedFix> AppliedFixes { get; init; } = [];
}

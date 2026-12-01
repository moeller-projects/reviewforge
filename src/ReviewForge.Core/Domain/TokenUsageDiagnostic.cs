using Microsoft.Extensions.AI;

namespace ReviewForge.Core.Domain;

/// <summary>Provider-reported usage; a missing count stays unknown when calls are combined.</summary>
public sealed record TokenUsageDiagnostic(long? InputTokens, long? OutputTokens, long? TotalTokens)
{
    public static TokenUsageDiagnostic From(UsageDetails? usage) => new(usage?.InputTokenCount,
        usage?.OutputTokenCount, usage?.TotalTokenCount ?? usage?.InputTokenCount + usage?.OutputTokenCount);

    public TokenUsageDiagnostic Add(TokenUsageDiagnostic other) => new(InputTokens + other.InputTokens,
        OutputTokens + other.OutputTokens, TotalTokens + other.TotalTokens);
}

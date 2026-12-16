using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

/// <summary>A candidate that was skipped, with the reason.</summary>
public sealed record SkippedPr(PrKey Pr, string Reason);

/// <summary>Result of one org-wide discovery sweep.</summary>
public sealed record DiscoveryReport(int Candidates, int Interesting,
    IReadOnlyList<PrKey> Enqueued, IReadOnlyList<SkippedPr> Skipped)
{
    public IReadOnlyList<ResolvePushPrRecovery> ResolvePushRecoveries { get; init; } = [];
}

/// <summary>The latest completed sweep, retained in memory only.</summary>
public sealed record CompletedDiscoverySweep(DateTimeOffset CompletedAt, DiscoveryReport Report);

namespace ReviewForge.Core.Domain;

public enum PullRequestState { Unknown, Active, Completed, Abandoned }

/// <summary>Cheap, read-only host metadata for any PR state. Null/unavailable metadata and
/// Unknown state are not evidence of closure. The full requested identity must be preserved.</summary>
public sealed record PullRequestMetadata(PrKey Pr, string? Title, string? RepositoryName,
    string? BrowserUrl, string? HeadSha, PullRequestState State);

using System.Diagnostics;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;


/// <summary>How a run entered the queue. Pre-migration durable rows (null column) read as
/// <see cref="Manual"/> — safe: no code existed to create a bot-authored head before the
/// loop guard shipped, so the worst case of misclassification is one redundant review of a
/// human head.</summary>
public enum EnqueueTrigger
{
    Manual,
    Discovery,
    ResolveCommand,
    FixCommand,
}

/// <summary>A review run waiting in the ingest queue.</summary>
public sealed record ReviewRequest(
    Guid RunId,
    PrKey Pr,
    DateTimeOffset EnqueuedAt,
    ActivityContext? EnqueueContext = null,
    string? HeadSha = null,
    EnqueueTrigger Trigger = EnqueueTrigger.Manual,
    RunKind Kind = RunKind.Review,
    bool ForceReview = false,
    int? FixThreadId = null);

/// <summary>Read-only pending/claimed row; claimed does not imply resumed pipeline progress.</summary>
public sealed record QueueRunSnapshot(ReviewRequest Request, bool IsClaimed);

public sealed record EnqueueResult(bool Accepted, int QueueDepth);

/// <summary>Bounded ingest queue shared by the review workers. The worker and endpoints only
/// see this port; production uses durable SQLite rows, while tests may inject test doubles.</summary>
public interface IReviewQueue
{
    /// <summary>Batch read of pending AND durable claimed rows for supplied PRs. Never claims or renews.</summary>
    Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct);

    /// <summary>Bounded global pending/claimed snapshot, independent of source inventory.
    /// Implementations which do not support dashboard history must fail explicitly.</summary>
    Task<IReadOnlyList<QueueRunSnapshot>> GetPendingHistoryAsync(int count, CancellationToken ct)
        => throw new NotSupportedException("This queue does not support global pending history.");

    int Capacity { get; }

    int ApproximateDepth { get; }

    EnqueueResult TryEnqueue(ReviewRequest request);

    IAsyncEnumerable<ReviewRequest> ReadAllAsync(CancellationToken ct);

    /// <summary>Acks a consumed request, deleting its durable queue row in production.</summary>
    void Acknowledge(Guid runId);

    /// <summary>Renews this consumer's durable claim so a long-running review is not
    /// reclaimed while still executing. This expiring durable lease is separate from the
    /// process-local PR reservation, which lasts until owner release. False or an exception
    /// must fence publication and promptly cancel execution; neither is ordinary shutdown.</summary>
    bool RenewClaim(Guid runId);

    /// <summary>The request when it is still live-queued (unclaimed); used for status
    /// read-through after a tracker miss.</summary>
    ReviewRequest? TryGetQueued(Guid runId);
}

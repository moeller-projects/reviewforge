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
    bool ForceReview = false);

/// <summary>Read-only pending/claimed row; claimed does not imply resumed pipeline progress.</summary>
public sealed record QueueRunSnapshot(ReviewRequest Request, bool IsClaimed);

/// <summary>Fencing handle for one durable queue attempt. Expiry is committed by the queue.</summary>
public sealed record QueueLease(Guid RunId, Guid Token, DateTimeOffset ExpiresAt);

/// <summary>A dequeued request paired with the lease that fences its owner.</summary>
public sealed record ClaimedReviewRequest(ReviewRequest Request, QueueLease Lease);

public sealed record EnqueueResult(bool Accepted, int QueueDepth);

/// <summary>Bounded durable ingest queue shared by the review workers. The worker and endpoints
/// see this port; production uses SQLite rows on the finding-store database.</summary>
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

    IAsyncEnumerable<ClaimedReviewRequest> ReadAllAsync(CancellationToken ct);

    /// <summary>Renews only a live lease owned by this attempt. Null means the attempt lost
    /// ownership or the lease expired; an expired lease cannot be revived.</summary>
    QueueLease? RenewClaim(QueueLease lease);

    /// <summary>Deletes a consumed request only when this exact live attempt owns its lease.</summary>
    bool Acknowledge(QueueLease lease);

    /// <summary>The request when it is still live-queued (unclaimed); used for status
    /// read-through after a tracker miss.</summary>
    ReviewRequest? TryGetQueued(Guid runId);

    /// <summary>Finds one pending row by its stable request ID, including claimed rows.
    /// A claim is not proof that a live worker started the run shell.</summary>
    QueueRunSnapshot? TryGetByRunId(Guid runId);
}

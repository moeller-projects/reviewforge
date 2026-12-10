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

    IAsyncEnumerable<ReviewRequest> ReadAllAsync(CancellationToken ct);

    /// <summary>Acks a consumed request. Durable implementations delete the row; the in-memory
    /// test implementation clears its pending lookup.</summary>
    void Acknowledge(Guid runId);

    /// <summary>Renews this consumer's durable claim so a long-running review is not
    /// reclaimed while still executing. False when this consumer no longer holds the row —
    /// the caller should let the run wind down rather than renew forever. The in-memory test
    /// implementation renews trivially.</summary>
    bool RenewClaim(Guid runId);

    /// <summary>The request when it is still live-queued (unclaimed); used for status
    /// read-through after a tracker miss.</summary>
    ReviewRequest? TryGetQueued(Guid runId);

    /// <summary>Finds one pending row by its stable request ID, including claimed rows.
    /// A claim is not proof that a live worker started the run shell.</summary>
    QueueRunSnapshot? TryGetByRunId(Guid runId);
}

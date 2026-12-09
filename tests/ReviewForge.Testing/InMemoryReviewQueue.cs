using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Testing;

/// <summary>Bounded channel queue for tests; pending requests are not durable.</summary>
public sealed class InMemoryReviewQueue : IReviewQueue
{
    private readonly int _Capacity;
    private readonly Channel<ReviewRequest> _Channel;
    private readonly ConcurrentDictionary<Guid, ReviewRequest> _Pending = new();

    public InMemoryReviewQueue(int capacity = 100)
    {
        _Capacity = capacity;
        // FullMode is irrelevant: the only write path is TryWrite (enqueue returns 503
        // when full instead of blocking HTTP callers). Kept explicit to document that
        // blocking producers are not a supported mode.
        _Channel = Channel.CreateBounded<ReviewRequest>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false,
            });
    }

    public int Capacity => _Capacity;

    public int ApproximateDepth => _Channel.Reader.Count;

    public EnqueueResult TryEnqueue(ReviewRequest request)
    {
        // _Pending must be registered BEFORE the channel write: a fast worker can
        // dequeue, complete, and ack in the window between TryWrite and registration,
        // which would resurrect a finished run as "Queued" on status read-through.
        _Pending[request.RunId] = request;
        var accepted = _Channel.Writer.TryWrite(request);
        var depth = _Channel.Reader.Count;
        if (!accepted)
        {
            _Pending.TryRemove(request.RunId, out _);
            QueueTelemetry.QueueRejected.Add(1);
        }

        return new EnqueueResult(accepted, depth);
    }

    public async IAsyncEnumerable<ReviewRequest> ReadAllAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var request in _Channel.Reader.ReadAllAsync(ct))
        {
            _Pending.TryRemove(request.RunId, out _);
            yield return request;
        }
    }

    public Action<Guid>? OnAcknowledge { get; set; }
    public Func<Guid, bool>? OnRenewClaim { get; set; }
    public Exception? ThrowOnRenewClaim { get; set; }

    public void Acknowledge(Guid runId)
    {
        _Pending.TryRemove(runId, out _);
        OnAcknowledge?.Invoke(runId);
    }

    public bool RenewClaim(Guid runId)
    {
        if (ThrowOnRenewClaim is not null) throw ThrowOnRenewClaim;
        return OnRenewClaim?.Invoke(runId) ?? true;
    }

    public ReviewRequest? TryGetQueued(Guid runId)
        => _Pending.TryGetValue(runId, out var request) ? request : null;

    public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingAsync(IReadOnlyCollection<PrKey> prs, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var keys = prs.ToHashSet();
        return Task.FromResult<IReadOnlyList<QueueRunSnapshot>>(
            _Pending.Values.Where(r => keys.Contains(r.Pr)).Select(r => new QueueRunSnapshot(r, false)).ToArray());
    }

    public Task<IReadOnlyList<QueueRunSnapshot>> GetPendingHistoryAsync(int count, CancellationToken ct)
    {
        if (count is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(count));
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<QueueRunSnapshot>>(_Pending.Values
            .OrderByDescending(r => r.EnqueuedAt).ThenByDescending(r => r.RunId.ToString("D"), StringComparer.Ordinal)
            .Take(count).Select(r => new QueueRunSnapshot(r, false)).ToArray());
    }

    public void Complete() => _Channel.Writer.Complete();
}

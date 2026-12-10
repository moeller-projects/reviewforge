using ReviewForge.Core.Domain;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>In-process reservation per PR. A claim never expires; the durable queue lease
/// determines whether an executing attempt may continue.</summary>
public sealed class InFlightClaims
{
    private readonly Dictionary<PrKey, ClaimEntry> _Claims = [];
    private readonly object _Gate = new();

    /// <summary>Number of currently held claims.</summary>
    public int ActiveCount
    {
        get
        {
            lock (_Gate) return _Claims.Count;
        }
    }

    /// <summary>Reserves the PR for this run; false (with the holder's logical run id) when occupied.</summary>
    public bool TryClaim(PrKey pr, Guid runId, out Guid? holder)
    {
        lock (_Gate)
        {
            if (_Claims.TryGetValue(pr, out var existing))
            {
                holder = existing.RunId;
                ClaimsTelemetry.ClaimRejected.Add(1);
                return false;
            }

            _Claims[pr] = new ClaimEntry(runId, runId);
            holder = null;
            ClaimsTelemetry.ClaimAcquired.Add(1);
            return true;
        }
    }

    /// <summary>Atomically hands an enqueue reservation to a queue attempt, or acquires a fresh
    /// claim after restart. A different active attempt of the same run is still a conflict.</summary>
    public bool TryClaimOrTransfer(
        PrKey pr, Guid runId, Guid reservationToken, Guid attemptToken, out Guid? holder)
    {
        lock (_Gate)
        {
            if (_Claims.TryGetValue(pr, out var existing))
            {
                if (existing.RunId == runId && existing.OwnerToken == reservationToken)
                {
                    _Claims[pr] = new ClaimEntry(runId, attemptToken);
                    holder = null;
                    return true;
                }

                holder = existing.RunId;
                ClaimsTelemetry.ClaimRejected.Add(1);
                return false;
            }

            _Claims[pr] = new ClaimEntry(runId, attemptToken);
            holder = null;
            ClaimsTelemetry.ClaimAcquired.Add(1);
            return true;
        }
    }

    /// <summary>Releases only this exact owner. The two-argument overload releases an enqueue
    /// reservation or short-lived action whose token is its run id.</summary>
    public void Release(PrKey pr, Guid runId)
        => Release(pr, runId, runId);

    public void Release(PrKey pr, Guid runId, Guid ownerToken)
    {
        lock (_Gate)
        {
            if (_Claims.TryGetValue(pr, out var existing)
                && existing.RunId == runId
                && existing.OwnerToken == ownerToken)
            {
                _Claims.Remove(pr);
            }
        }
    }

    /// <summary>Logical-run inspection for status and diagnostics; it does not prove attempt ownership.</summary>
    public bool IsHeldBy(PrKey pr, Guid runId)
    {
        lock (_Gate)
        {
            return _Claims.TryGetValue(pr, out var existing) && existing.RunId == runId;
        }
    }

    /// <summary>Attempt-specific ownership check for publication guards.</summary>
    public bool IsHeldBy(PrKey pr, Guid runId, Guid ownerToken)
    {
        lock (_Gate)
        {
            return _Claims.TryGetValue(pr, out var existing)
                   && existing.RunId == runId
                   && existing.OwnerToken == ownerToken;
        }
    }

    /// <summary>Atomic read-only copy of current logical run owners.</summary>
    public IReadOnlyDictionary<PrKey, Guid> Snapshot()
    {
        lock (_Gate)
        {
            return _Claims.ToDictionary(pair => pair.Key, pair => pair.Value.RunId);
        }
    }

    /// <summary>True when the PR has any in-process reservation.</summary>
    public bool IsClaimed(PrKey pr)
    {
        lock (_Gate) return _Claims.ContainsKey(pr);
    }

    private sealed record ClaimEntry(Guid RunId, Guid OwnerToken);
}

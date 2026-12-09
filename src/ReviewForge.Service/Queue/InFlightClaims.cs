using ReviewForge.Core.Domain;
using ReviewForge.Core.Telemetry;

namespace ReviewForge.Service;

/// <summary>Per-PR in-process reservation. Released by the owner in finally; a restart clears all.</summary>
public sealed class InFlightClaims
{
    private readonly Dictionary<PrKey, Guid> _Claims = [];
    private readonly object _Gate = new();

    public int ActiveCount
    {
        get { lock (_Gate) return _Claims.Count; }
    }

    /// <summary>Reserves the PR; false with the current owner when already claimed.</summary>
    public bool TryClaim(PrKey pr, Guid runId, out Guid? holder)
    {
        lock (_Gate)
        {
            if (_Claims.TryGetValue(pr, out var existing))
            {
                holder = existing;
                ClaimsTelemetry.ClaimRejected.Add(1);
                return false;
            }
            _Claims.Add(pr, runId);
            holder = null;
            ClaimsTelemetry.ClaimAcquired.Add(1);
            return true;
        }
    }

    /// <summary>Releases only this owner's reservation, atomically with ownership checks.</summary>
    public void Release(PrKey pr, Guid runId)
    {
        lock (_Gate)
        {
            if (_Claims.TryGetValue(pr, out var existing) && existing == runId)
                _Claims.Remove(pr);
        }
    }

    public bool IsHeldBy(PrKey pr, Guid runId)
    {
        lock (_Gate) return _Claims.TryGetValue(pr, out var existing) && existing == runId;
    }

    /// <summary>Atomic read-only copy of holders. Never changes ownership.</summary>
    public IReadOnlyDictionary<PrKey, Guid> Snapshot()
    {
        lock (_Gate) return new Dictionary<PrKey, Guid>(_Claims);
    }

    public bool IsClaimed(PrKey pr)
    {
        lock (_Gate) return _Claims.ContainsKey(pr);
    }
}

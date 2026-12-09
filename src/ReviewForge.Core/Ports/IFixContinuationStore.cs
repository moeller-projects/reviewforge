using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;

/// <summary>Operational AutoFix continuation for the same queued execution, not a second run.
/// Callers validate eligibility before selection. Missing work returns null; corruption and conflicts fail visibly.
/// Pending checkpoints protect their run context from history retention. Execution completion is independent.</summary>
public interface IFixContinuationStore
{
    Task<FixContinuation?> GetFixContinuationAsync(Guid runId, CancellationToken ct);

    /// <summary>Create once, or return existing progress only when the immutable selection is identical.</summary>
    Task<FixContinuation> CreateFixContinuationAsync(FixContinuationSelection selection, CancellationToken ct);

    /// <summary>Atomically advance one selected item. A stale revision or replacement binding/outcome throws.</summary>
    Task<FixContinuation> AdvanceFixContinuationAsync(Guid runId, long expectedRevision, string key,
        FixContinuationProgress next, CancellationToken ct);
}

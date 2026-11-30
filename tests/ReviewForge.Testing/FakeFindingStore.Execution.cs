using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public partial class FakeFindingStore : IRunExecutionStore
{
    private readonly HashSet<Guid> _FinalizedExecutions = [];
    public bool ThrowOnExecutionRead { get; set; }
    public bool ThrowOnExecutionFinalize { get; set; }
    public Action<CancellationToken>? BeforeExecutionRead { get; set; }

    public async Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct)
    {
        BeforeExecutionRead?.Invoke(ct);
        ct.ThrowIfCancellationRequested();
        if (ThrowOnExecutionRead) throw new InvalidOperationException("execution read failed");
        lock (_FinalizedExecutions)
            if (_FinalizedExecutions.Contains(runId)) return true;
        // Deliberately retain legacy read failure knobs for legacy recovery tests.
        return (await ReadModelProfileAsync(runId, 0, 1, DateTimeOffset.UtcNow, ct)).Finalized;
    }

    public Task FinalizeExecutionAsync(Guid runId, DateTimeOffset completedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnExecutionFinalize) throw new InvalidOperationException("execution finalization failed");
        lock (_FinalizedExecutions) _FinalizedExecutions.Add(runId);
        return Task.CompletedTask;
    }
}

namespace ReviewForge.Core.Ports;

/// <summary>Durable execution completion, independent of diagnostic capture and retention.
/// A finalized marker must be paired with a terminal run before acknowledging reclaimed work.</summary>
public interface IRunExecutionStore
{
    Task<bool> IsExecutionFinalizedAsync(Guid runId, CancellationToken ct);
    Task FinalizeExecutionAsync(Guid runId, DateTimeOffset completedAt, CancellationToken ct);
}

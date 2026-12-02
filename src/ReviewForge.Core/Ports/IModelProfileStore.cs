using ReviewForge.Core.Profiling;

namespace ReviewForge.Core.Ports;

public sealed record ModelProfilePage(string State, Guid RunId, Guid? ProfileId, long ObservedCalls,
    bool Truncated, bool Incomplete, IReadOnlyList<ModelCallRecord> Calls, long? NextSequence,
    int SchemaVersion = 1, string RetryCoverage = "sdk-internal-unavailable", ModelProfileAggregate? Aggregate = null,
    bool Finalized = false, IReadOnlyList<ExecutionActivityRecord>? Activities = null)
{
    public const string LegacyUnavailable = "legacy-unavailable";
    public const string ProfilingUnavailable = "profiling-unavailable";
}

/// <summary>Historical metadata readers and cleanup. Write methods remain solely for legacy
/// import/fixture compatibility; production executions must never call them.</summary>
public interface IModelProfileStore
{
    /// <summary>Legacy fixture/import compatibility only; not an execution lifecycle signal.</summary>
    Task<Guid> BeginModelProfileAsync(ModelProfileSnapshot profile, CancellationToken ct);
    /// <summary>Legacy fixture/import compatibility only; new runs finalize IRunExecutionStore.</summary>
    Task FinalizeModelProfileAsync(ModelProfileSnapshot profile, DateTimeOffset completedAt,
        DateTimeOffset expiresAt, bool incomplete, CancellationToken ct);
    Task<ModelProfilePage> ReadModelProfileAsync(Guid runId, long afterSequence, int count, DateTimeOffset now, CancellationToken ct);
    Task<int> ExpireModelProfilesAsync(DateTimeOffset now, int batchSize, CancellationToken ct);
}

namespace ReviewForge.Core.Profiling;

// Historical metadata DTOs only. New executions record no conversation transcript; lifecycle uses independent completion markers.
public enum ModelCallProfile { Unspecified, Review, Triage, Fix, Verifier }

/// <summary>Legacy closed metadata contract; never add source content or raw provider bags.</summary>
public sealed record ModelCallRecord(Guid RunId, Guid ProfileId, Guid CallId, long Sequence,
    string Stage, ModelCallProfile Profile, string? Provider, string? Model,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, double? DurationMilliseconds,
    string Outcome, long? InputTokens, long? OutputTokens, long? TotalTokens,
    decimal? Cost = null, string? Currency = null, string? CostProvenance = null,
    int SchemaVersion = 1, string RetryCoverage = "sdk-internal-unavailable",
    long? CachedInputTokens = null, long? ReasoningTokens = null,
    Guid? ParentCallId = null, int? AttemptNumber = null,
    string CollectionCoverage = "observed-provider-calls", string CostCoverage = "provider-not-reported",
    Guid? LogicalCallId = null, Guid? AttemptId = null);

public sealed record ModelTokenSummary(long? Tokens, long ReportedCalls, long ObservedCalls)
{
    public string Coverage => ReportedCalls == 0 ? "unavailable" : ReportedCalls == ObservedCalls ? "complete" : "partial";
}

public sealed record ModelUsageSummary(ModelTokenSummary InputTokens, ModelTokenSummary OutputTokens,
    ModelTokenSummary TotalTokens, ModelTokenSummary CachedInputTokens, ModelTokenSummary ReasoningTokens);

public sealed record ModelProfileAggregate(long CompletedCalls, long FailedCalls, long CancelledCalls,
    long InterruptedCalls, double ObservedDurationMilliseconds, long? ProviderIncompleteCalls = null,
    ModelUsageSummary? Usage = null, IReadOnlyDictionary<string, ModelProfileAggregate>? Stages = null,
    long? ObservedCalls = null, IReadOnlyDictionary<string, ExecutionActivitySummary>? Activities = null);

public sealed record ModelProfileSnapshot(Guid RunId, Guid ProfileId, long ObservedCalls, bool Truncated,
    IReadOnlyList<ModelCallRecord> Calls, int SchemaVersion = 1, ModelProfileAggregate? Aggregate = null, bool Incomplete = false,
    IReadOnlyList<ExecutionActivityRecord>? Activities = null);

public sealed record ExecutionActivityRecord(Guid RunId, Guid ProfileId, Guid Id, long Sequence,
    string Kind, string Stage, ModelCallProfile Profile, Guid? ParentId, Guid? LogicalCallId,
    Guid? AttemptId, int? AttemptNumber, string? ToolName, DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt = null, double? DurationMilliseconds = null, string Outcome = "interrupted",
    double? GovernorWaitMilliseconds = null, double? BackoffMilliseconds = null,
    string ParentCoverage = "observed", int SchemaVersion = 2);

public sealed record ExecutionActivitySummary(long Observed, long Completed, long Failed, long Cancelled,
    long Interrupted, long MissingParent, double DurationMilliseconds, double? GovernorWaitMilliseconds,
    double? BackoffMilliseconds);

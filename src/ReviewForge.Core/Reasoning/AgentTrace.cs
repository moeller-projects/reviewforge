using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Reasoning;

public enum AgentTraceStage { ExecuteReasoning, VerifyFindings, TriageComments, ApplyFixes }
public enum AgentTraceOutcome { Returned, Failed, Cancelled }

public sealed record AgentTraceCorrelation(Guid RunId, RunKind RunKind, AgentTraceStage Stage);
public sealed record AgentTraceContent(string Kind, string Text, string? CallId = null, string? Name = null);
public sealed record AgentTraceMessage(string Role, IReadOnlyList<AgentTraceContent> Contents);

/// <summary>Safe, bounded operator projection, not a resumable SDK session or proof of run completion.</summary>
public sealed record AgentTrace(
    Guid RunId, Guid PassId, string RunKind, string Stage, string Profile,
    DateTimeOffset StartedAtUtc, DateTimeOffset EndedAtUtc, string Outcome,
    bool Truncated, int OmittedContentCount, bool RedactionsApplied, IReadOnlyList<AgentTraceMessage> Messages)
{
    public int SchemaVersion => 1;
    public string HistoryCoverage => "retained-session-history";
}

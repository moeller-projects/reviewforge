namespace ReviewForge.Core.Domain;

public enum ResolutionOutcome
{
    Fixed,
    AgentDeclined,
    NonIssue,
    Question,
    AlreadyFixed,
    OutOfScope,
    VerifyFailed,
    PushFailed,
    Deferred,
    // Durable pre-send evidence; manual reconciliation is required before another resolve push.
    PushUnconfirmed
}

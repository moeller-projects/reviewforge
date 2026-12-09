namespace ReviewForge.Core.Domain;

public enum DecisionOrigin { Unknown = 0, Human = 1, Policy = 2 }

/// <summary>A human decision, independent of model verification and external publication.</summary>
public enum FindingDecisionState
{
    Pending,
    Approved,
    Rejected,
    Deferred,
}

/// <summary>An immutable, revision-scoped decision event. Version zero represents no stored
/// decision; persisted events start at one. Actor records the identity actually established
/// by authentication (a shared-key session is not a named human).</summary>
public sealed record FindingDecision
{
    public const int MaxReasonLength = 2000;
    public const int MaxActorLength = 128;

    public Guid RunId { get; }
    public string FindingId { get; }
    public string HeadSha { get; }
    public FindingDecisionState State { get; }
    public string? Reason { get; }
    public string Actor { get; }
    public DecisionOrigin Origin { get; }
    public DateTimeOffset DecidedAt { get; }
    public long Version { get; }

    private FindingDecision(Guid runId, string findingId, string headSha, FindingDecisionState state,
        string? reason, string actor, DateTimeOffset decidedAt, long version, DecisionOrigin origin)
    {
        RunId = runId;
        FindingId = findingId;
        HeadSha = headSha;
        State = state;
        Reason = reason;
        Actor = actor;
        Origin = origin;
        DecidedAt = decidedAt;
        Version = version;
    }

    /// <summary>Explicit authenticated approval boundary only; automation must use PolicyApproval.</summary>
    public static FindingDecision Record(Guid runId, string findingId, string headSha, FindingDecisionState state,
        string? reason, string actor, DateTimeOffset decidedAt, long version)
        => Restore(runId, findingId, headSha, state, reason, actor, decidedAt, version, DecisionOrigin.Human);

    public static FindingDecision PolicyApproval(Guid runId, string findingId, string headSha, DateTimeOffset decidedAt)
        => Restore(runId, findingId, headSha, FindingDecisionState.Approved, null, "policy:auto", decidedAt, 1, DecisionOrigin.Policy);

    /// <summary>Reads typed persisted provenance; absent legacy provenance stays Unknown.</summary>
    public static FindingDecision Restore(Guid runId, string findingId, string headSha, FindingDecisionState state,
        string? reason, string actor, DateTimeOffset decidedAt, long version, DecisionOrigin origin = DecisionOrigin.Unknown)
    {
        if (!Enum.IsDefined(origin)) throw new ArgumentOutOfRangeException(nameof(origin));
        if (origin == DecisionOrigin.Human && actor is not ("header-key" or "dashboard-session") ||
            origin == DecisionOrigin.Policy && (actor != "policy:auto" || state != FindingDecisionState.Approved || version != 1))
            throw new ArgumentException("Decision origin and actor/state/version disagree.", nameof(actor));
        if (runId == Guid.Empty) throw new ArgumentException("Run identity is required.", nameof(runId));
        ArgumentException.ThrowIfNullOrWhiteSpace(findingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(headSha);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);
        if (!Enum.IsDefined(state)) throw new ArgumentOutOfRangeException(nameof(state));
        if (version < 1) throw new ArgumentOutOfRangeException(nameof(version));
        reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        if (state == FindingDecisionState.Rejected && reason is null)
            throw new ArgumentException("Rejection requires a reason.", nameof(reason));
        if (reason?.Length > MaxReasonLength)
            throw new ArgumentException($"Reason must not exceed {MaxReasonLength} characters.", nameof(reason));
        if (actor.Length > MaxActorLength)
            throw new ArgumentException($"Actor must not exceed {MaxActorLength} characters.", nameof(actor));
        return new FindingDecision(runId, findingId, headSha, state, reason, actor, decidedAt, version, origin);
    }
}

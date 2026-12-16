using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

/// <summary>Run-local board/filter/draft state. Never persisted in browser storage.</summary>
public sealed class FindingWorkspaceState
{
    public string? FocusedId { get; set; }
    public IReadOnlyList<string>? ReviewOrder { get; set; }
    public bool Advance { get; set; } = true;
    public bool Complete { get; set; }
    public RejectionComposerState? Rejection { get; set; }
    public bool HasUnsaved => Rejection?.HasUnsaved == true || Drafts.Values.Any(d => d.Dirty);
    public BatchFindingDecisionResponse? Batch { get; private set; }

    public bool ApplyDecisionResult(SetFindingDecisionRequest request, BrowserResult<FindingDecisionResponse> result)
    {
        var confirmed = result.Outcome == BrowserOutcome.Ok && result.Value?.Status == FindingDecisionStatus.Saved
            && result.Value.CurrentVersion > request.ExpectedVersion;
        if (confirmed) Drafts.Remove(request.FindingId);
        return confirmed;
    }

    public bool ApplyBatchResult(BatchFindingDecisionRequest request, BrowserResult<BatchFindingDecisionResponse> result)
    {
        var structured = result.Outcome is BrowserOutcome.Ok or BrowserOutcome.Conflict or BrowserOutcome.Invalid or BrowserOutcome.NotFound
            && result.Value is { } value && value.Items.Count == request.Selections.Count
            && request.Selections.All(s => value.Items.Count(i => i.FindingId == s.FindingId) == 1);
        BatchFindingDecisionResponse batch = structured ? result.Value! : new("unconfirmed", request.Selections.Select(s => new BatchFindingDecisionItem(s.FindingId, BatchFindingDecisionStatus.Unknown)).ToArray());
        Batch = batch with
        {
            Items = batch.Items.Select(item =>
            {
                var submitted = request.Selections.First(s => s.FindingId == item.FindingId);
                if (item.Status != BatchFindingDecisionStatus.Saved) return item;
                // A malformed success is not confirmation of a write.
                if (item.CurrentVersion != submitted.ExpectedVersion + 1) return item with { Status = BatchFindingDecisionStatus.Unknown };
                Drafts.Remove(item.FindingId);
                return item;
            }).ToArray()
        };
        if (request.Selections.All(s => s.State == FindingDecisionState.Rejected)) Rejection?.Apply(Batch);
        return structured;
    }

    public string? DecisionBlockReason(RunFindingDto finding, string headSha, bool disabled) =>
        DecisionBlockReason(finding, headSha, disabled, Drafts.GetValueOrDefault(finding.FindingId));
    public static string? DecisionBlockReason(RunFindingDto finding, string headSha, bool disabled, FindingEditorDraft? draft)
    {
        if (disabled) return "Actions are unavailable while busy, stale or signed out.";
        if (!finding.CanDecide || string.IsNullOrWhiteSpace(headSha)) return "Only completed draft findings with a reviewed revision can be decided.";
        if (draft is { Dirty: true } && draft.Version != finding.DecisionVersion)
            return "Authoritative decision changed. Review the current version before saving.";
        return null;
    }
    public void AdvanceAfterSave(string savedId, IReadOnlyList<string> previousOrder, IReadOnlyList<RunFindingDto> findings)
    {
        if (!Advance) return;
        var matching = Matching(findings);
        var index = previousOrder.ToList().IndexOf(savedId);
        var next = previousOrder.Skip(index + 1).Concat(previousOrder.Take(Math.Max(index, 0)))
            .FirstOrDefault(id => id != savedId && matching.Any(f => f.FindingId == id && (f.Decision?.State ?? FindingDecisionState.Pending) == FindingDecisionState.Pending));
        Complete = !matching.Any(f => (f.Decision?.State ?? FindingDecisionState.Pending) == FindingDecisionState.Pending);
        if (next is not null) FocusedId = next;
    }
    public IReadOnlyList<RunFindingDto> Pending(IReadOnlyList<RunFindingDto> findings) => Matching(findings)
        .Where(f => (f.Decision?.State ?? FindingDecisionState.Pending) == FindingDecisionState.Pending).ToArray();
    public string? PendingExclusion(RunFindingDto finding, string headSha) => DecisionBlockReason(finding, headSha, false)
        ?? (Drafts.GetValueOrDefault(finding.FindingId)?.Dirty == true ? "Unsaved decision draft" : null);
    public string? PendingBlockReason(IReadOnlyList<RunFindingDto> findings, string headSha, bool disabled)
    {
        if (disabled) return "Actions are unavailable while busy, stale or signed out.";
        var count = Pending(findings).Count(f => PendingExclusion(f, headSha) is null);
        return count == 0 ? "No matching pending findings can be decided."
            : count > FindingDecisionService.MaxBatchSize ? "At most 500 findings per batch. Narrow the filters." : null;
    }
    public BatchFindingDecisionRequest? SnapshotPending(IReadOnlyList<RunFindingDto> findings, string headSha, bool disabled) =>
        PendingBlockReason(findings, headSha, disabled) is not null ? null : new(headSha, Array.AsReadOnly(Pending(findings)
            .Where(f => PendingExclusion(f, headSha) is null)
            .Select(f => new BatchFindingDecisionSelection(f.FindingId, f.DecisionVersion, FindingDecisionState.Approved, null)).ToArray()));

    public Dictionary<string, FindingEditorDraft> Drafts { get; } = new(StringComparer.Ordinal);
    public string Search { get; set; } = "";
    public string Pipeline { get; set; } = "all";
    public string Decision { get; set; } = "all";
    public string Publication { get; set; } = "all";
    public string Severity { get; set; } = "all";
    public string Sort { get; set; } = "severity";
    public static FindingPayloadDto? Payload(RunFindingDto f) => f.Candidate ?? f.AcceptedFinding;
    public static string PipelineLabel(RunFindingDto f) => f.Evidence?.Validation == FindingValidationStatus.Rejected || f.Evidence?.Verification == FindingVerificationStatus.Rejected
        ? "Pipeline-rejected" : f.AcceptedFinding is not null ? "Pipeline-accepted" : "Unavailable";
    public static string PublicationLabel(RunFindingDto f) => f.PublicationUnknown || f.Published is null ? "Unknown" : f.Published == true ? "Posted" : "Unpublished";
    public IReadOnlyList<RunFindingDto> Matching(IReadOnlyList<RunFindingDto> findings) => findings.Where(f =>
        (Pipeline == "all" || PipelineLabel(f) == Pipeline) &&
        (Decision == "all" || (f.Decision?.State ?? FindingDecisionState.Pending).ToString() == Decision) &&
        (Publication == "all" || (Publication == "Previously known" ? f.PreviouslyKnown : PublicationLabel(f) == Publication)) &&
        (Severity == "all" || string.Equals(Payload(f)?.Severity, Severity, StringComparison.OrdinalIgnoreCase)) &&
        (Search.Length == 0 || new[] { Payload(f)?.Title, Payload(f)?.RuleId, Payload(f)?.Anchor?.FilePath }.Any(s => s?.Contains(Search, StringComparison.OrdinalIgnoreCase) == true)))
        .OrderBy(f => Sort == "severity" ? SeverityRank(Payload(f)?.Severity) : 0)
        .ThenBy(f => Payload(f)?.Anchor?.FilePath, StringComparer.Ordinal)
        .ThenBy(f => Payload(f)?.Anchor?.StartLine ?? 0)
        .ThenBy(f => f.FindingId, StringComparer.Ordinal).ToArray();
    private static int SeverityRank(string? severity) => severity?.ToLowerInvariant() switch { "critical" => 0, "high" => 1, "medium" => 2, "low" => 3, _ => 4 };
    public void Reconcile(IReadOnlyList<RunFindingDto> findings)
    {
        if (!findings.Any(f => f.FindingId == FocusedId)) FocusedId = findings.FirstOrDefault()?.FindingId;
    }
}

public sealed class FindingEditorDraft(long version, FindingDecisionState state, string reason)
{
    public long Version { get; set; } = version;
    public FindingDecisionState State { get; set; } = state;
    public string Reason { get; set; } = reason;
    public bool Dirty { get; set; }
}

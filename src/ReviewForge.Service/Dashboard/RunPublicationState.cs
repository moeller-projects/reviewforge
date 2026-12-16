using ReviewForge.Core.Domain;

namespace ReviewForge.Service;

/// <summary>One run's frozen publication intent and observed outcomes. Never retries or performs IO.</summary>
internal sealed class RunPublicationState
{
    public HashSet<string> Unknown { get; } = new(StringComparer.Ordinal);
    public PublishSelectedDraftRequest? Confirmation { get; private set; }
    public IReadOnlyList<PublicationPreviewItem> Preview { get; private set; } = [];
    public PublishSelectedDraftResult? Result { get; private set; }
    public bool CompletedChunk { get; private set; }
    private readonly List<PublishFindingOutcome> _Outcomes = [];
    private bool _Accepted;
    private string? _ErrorCode;

    public static bool HeadChanged(RunDetailsResponse? details) => !string.IsNullOrWhiteSpace(details?.ReviewedHeadSha)
        && !string.IsNullOrWhiteSpace(details?.Source?.CurrentHeadSha)
        && !string.Equals(details.ReviewedHeadSha, details.Source.CurrentHeadSha, StringComparison.OrdinalIgnoreCase);

    public string? Exclusion(RunDetailsResponse details, FindingWorkspaceState workspace, RunFindingDto finding) => HeadChanged(details) ? "Reviewed head changed"
        : string.IsNullOrWhiteSpace(details.ReviewedHeadSha) ? "Reviewed head unavailable"
        : details.Status.Kind != RunKind.ReviewDraft || details.Status.State != RunState.Completed ? "Read-only run"
        : workspace.Drafts.GetValueOrDefault(finding.FindingId)?.Dirty == true ? "Unsaved decision draft"
        : PublicationPreviewItem.Exclusion(finding, Unknown.Contains(finding.FindingId));

    public void Prepare(RunDetailsResponse details, FindingWorkspaceState workspace)
    {
        var selection = details.Findings.Where(f => Exclusion(details, workspace, f) is null)
            .Select(f => new PublishFindingSelection(f.FindingId, f.DecisionVersion)).ToArray();
        if (selection.Length == 0 || string.IsNullOrWhiteSpace(details.ReviewedHeadSha)) return;
        Preview = details.Findings.Where(f => f.Decision?.State == FindingDecisionState.Approved)
            .Select(f => PublicationPreviewItem.From(f, Exclusion(details, workspace, f))).ToArray();
        Confirmation = new(details.ReviewedHeadSha, Array.AsReadOnly(selection));
    }

    public void CancelConfirmation() => Confirmation = null;

    public void Observe(IReadOnlyList<RunFindingDto> findings)
    {
        foreach (var finding in findings.Where(f => f.PublicationUnknown)) Unknown.Add(finding.FindingId);
        Unknown.RemoveWhere(key => findings.Any(f => f.FindingId == key && f.Published == true));
    }

    public void ApplyPublication(PublishSelectedDraftRequest request, BrowserResult<PublishSelectedDraftResult> result)
    {
        Confirmation = null;
        Result = result.Value;
        if (result.Value is { } publication)
            foreach (var item in publication.Findings.Where(f => f.Status == PublishFindingStatus.Unknown)) Unknown.Add(item.FindingId);
        if (result.Outcome is not (BrowserOutcome.Ok or BrowserOutcome.Conflict or BrowserOutcome.Invalid))
            foreach (var selection in request.Selections!) Unknown.Add(selection.FindingId);
    }

    public string[][] BeginReconciliation()
    {
        _Outcomes.Clear();
        _Accepted = true;
        _ErrorCode = null;
        CompletedChunk = false;
        // Freeze membership once: unresolved findings in an early chunk must not starve later IDs.
        return Unknown.ToArray().Chunk(100).ToArray();
    }

    public void ApplyReconciliation(IReadOnlyList<string> chunk, PublishSelectedDraftResult reconciliation)
    {
        CompletedChunk = true;
        var requested = chunk.ToHashSet(StringComparer.Ordinal);
        var confirmedOutcomes = reconciliation.Findings.Where(f => requested.Contains(f.FindingId)).ToArray();
        _Outcomes.AddRange(confirmedOutcomes);
        foreach (var item in confirmedOutcomes.Where(f => f.Status == PublishFindingStatus.AlreadyPosted)) Unknown.Remove(item.FindingId);
        _Accepted &= reconciliation.Accepted;
        _ErrorCode ??= reconciliation.ErrorCode;
        Result = new(_Accepted, _ErrorCode, _Outcomes.ToArray());
    }
}

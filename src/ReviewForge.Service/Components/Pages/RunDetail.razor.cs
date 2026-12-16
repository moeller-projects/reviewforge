using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;

namespace ReviewForge.Service.Components.Pages;

public partial class RunDetail
{
    [Parameter] public Guid RunId { get; set; }
    [SupplyParameterFromQuery(Name = "section")] public string? InitialSection { get; set; }
    private RunDetailsResponse? _Details;
    private DashboardRefreshLoop? _Refresh;
    private CancellationTokenSource? _Route;
    private readonly List<Task> _Retired = [];
    private FindingWorkspaceState _Workspace = new();
    private RunPublicationState _Publication = new();
    private bool HasUnsaved => _Workspace.HasUnsaved;
    private FindingDecisionHistoryResponse? _History;
    private string? _HistoryId, _Message;
    private string _Section = "Findings";
    private string? _ProfileStage;
    private void SelectProfileStage(string stage) => _ProfileStage = stage;
    private Guid? _LoadedId;
    private long _Generation;
    private bool _PendingRoute, _Disposed, _Loading, _Saving, _Posting, _HistoryLoading, _Reconciling, _Comparing, _Stale, _AuthenticationExpired, _RefreshRequested;
    private bool Busy => _Loading || _Saving || _Posting || _HistoryLoading || _Reconciling || _Comparing || _Publication.Confirmation is not null;
    private bool CanCompare => _Details is { } details && details.Status.Kind == RunKind.ReviewDraft && details.Status.State == RunState.Completed
        && !string.IsNullOrWhiteSpace(details.ReviewedHeadSha) && !HeadChanged
        && details.Findings.Any(f => f.PublicationEligible && f.Published == false && !f.PublicationUnknown && !_Publication.Unknown.Contains(f.FindingId));
    private bool HeadChanged => RunPublicationState.HeadChanged(_Details);
    private int EligibleSelected => _Details?.Findings.Count(CanSelect) ?? 0;
    private string? PublicationBlockReason => Busy || _Stale || _AuthenticationExpired ? "Refresh or wait for the current operation before posting."
        : HeadChanged ? "The reviewed head changed. Start a new draft." : EligibleSelected == 0 ? "No eligible approved findings to post." : null;
    private bool CanSelect(RunFindingDto f) => PublicationExclusion(f) is null;
    private string? PublicationExclusion(RunFindingDto f) => _Details is null ? "Reviewed head unavailable"
        : _Publication.Exclusion(_Details, _Workspace, f);

    protected override void OnParametersSet()
    {
        if (_LoadedId == RunId) return;
        _LoadedId = RunId;
        _Generation++;
        _Route?.Cancel();
        if (_Refresh is not null) _Retired.Add(_Refresh.DisposeAsync().AsTask());
        _Route?.Dispose();
        _Route = new();
        _Refresh = null;
        _Details = null;
        _Publication = new();
        _History = null;
        _HistoryId = _Message = _ProfileStage = null;
        _Section = InitialSection?.ToLowerInvariant() switch { "execution" => "Execution", "summary" or "context" => "Summary", _ => "Findings" };
        _Workspace = new();
        _Loading = true;
        _Saving = _Posting = _HistoryLoading = _Reconciling = _Comparing = _Stale = _AuthenticationExpired = false;
        _PendingRoute = true;
    }
    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_PendingRoute || _Disposed) return Task.CompletedTask;
        _PendingRoute = false;
        var generation = _Generation;
        var id = RunId;
        _RefreshRequested = true;
        _Refresh = new(Clock, () => _Details?.Status.State is RunState.Queued or RunState.Running,
            ct => InvokeAsync(() => LoadAsync(id, generation, ct)));
        _Refresh.Start();
        return Task.CompletedTask;
    }
    private bool Current(long generation) => !_Disposed && generation == _Generation;
    private async Task LoadAsync(Guid id, long generation, CancellationToken ct)
    {
        if (!Current(generation) || _AuthenticationExpired || _Saving || _Posting || _HistoryLoading || _Reconciling || _Comparing || _Publication.Confirmation is not null) return;
        if (!_RefreshRequested && _Details?.Status.State is not (RunState.Queued or RunState.Running)) return;
        _RefreshRequested = false;
        _Loading = true;
        StateHasChanged();
        var result = await Browser.GetRunDetailsAsync(id, ct);
        if (!Current(generation)) return;
        _Loading = false;
        if (result.Outcome == BrowserOutcome.Ok && result.Value is { } value)
        {
            var firstSnapshot = _Details is null;
            _Details = value;
            if (firstSnapshot && string.IsNullOrWhiteSpace(InitialSection) && value.Status.State is RunState.Queued or RunState.Running or RunState.Failed) _Section = "Execution";
            _Stale = false;
            _Workspace.Reconcile(value.Findings);
            _Publication.Observe(value.Findings);
        }
        else if (result.Outcome != BrowserOutcome.Cancelled)
        {
            _Stale = true;
            if (result.Outcome == BrowserOutcome.NotFound) _Details = null;
            Fail(result.Outcome, result.Outcome == BrowserOutcome.NotFound ? "Run not found." : "Could not refresh run. Any previous snapshot is stale; actions are disabled until refresh succeeds.");
        }
        StateHasChanged();
    }
    private Task RefreshAsync()
    {
        if (_Disposed || _AuthenticationExpired) return Task.CompletedTask;
        _RefreshRequested = true;
        return _Refresh?.RequestAsync() ?? Task.CompletedTask;
    }
    private async Task CompareAsync()
    {
        if (Busy || _Stale || _AuthenticationExpired || !CanCompare || _Route is null) return;
        var generation = _Generation;
        _Comparing = true;
        var result = await Browser.CompareDraftAsync(RunId, new(_Details!.ReviewedHeadSha!), _Route.Token);
        if (!Current(generation)) return;
        _Comparing = false;
        if (result.Outcome == BrowserOutcome.Ok && result.Value is { Accepted: true } value)
        {
            await RefreshAsync();
            if (!Current(generation)) return;
            _Message = _Stale ? "Comparison saved, but refresh failed. Refresh before continuing. Nothing was published."
                : $"Compared {value.ComparedCount} finding(s) with current threads. Nothing was approved or published; publication will recheck again.";
        }
        else if (result.Outcome is BrowserOutcome.Conflict or BrowserOutcome.Invalid or BrowserOutcome.NotFound)
        {
            await RefreshAsync();
            if (!Current(generation)) return;
            _Message = "Comparison was not completed. The PR may be busy or its reviewed head changed. Review refreshed data before trying again; nothing was published.";
        }
        else
        {
            _Stale = true;
            Fail(result.Outcome, "Comparison could not be completed. Refresh before continuing; nothing was published.");
        }
    }
    private void PreparePublication()
    {
        if (Busy || _Stale || _AuthenticationExpired || HeadChanged || _Details is null) return;
        _Publication.Prepare(_Details, _Workspace);
    }
    private void CancelPublication() { if (!_Posting) _Publication.CancelConfirmation(); }
    private async Task SaveAsync(SetFindingDecisionRequest request)
    {
        if (Busy || _Stale || _AuthenticationExpired || _Route is null || _Details is null
            || _Details.Status.Kind != RunKind.ReviewDraft || _Details.Status.State != RunState.Completed) return;
        var finding = _Details.Findings.FirstOrDefault(f => f.FindingId == request.FindingId);
        if (finding is null || _Workspace.DecisionBlockReason(finding, _Details.ReviewedHeadSha ?? "", false) is not null
            || request.HeadSha != _Details.ReviewedHeadSha || request.ExpectedVersion != finding.DecisionVersion
            || (request.State == FindingDecisionState.Rejected && string.IsNullOrWhiteSpace(request.Reason))) return;
        var order = _Workspace.ReviewOrder ?? _Workspace.Matching(_Details.Findings).Select(f => f.FindingId).ToArray();
        var generation = _Generation;
        var id = RunId;
        _Saving = true;
        var result = await Browser.SetFindingDecisionAsync(id, request, _Route.Token);
        if (!Current(generation)) return;
        _Saving = false;
        var confirmed = _Workspace.ApplyDecisionResult(request, result);
        _History = null;
        _HistoryId = null;
        if (result.Outcome is BrowserOutcome.Ok or BrowserOutcome.Conflict)
        {
            await RefreshAsync();
            if (!Current(generation)) return;
            if (confirmed && !_Stale && _Details is not null) _Workspace.AdvanceAfterSave(request.FindingId, order, _Details.Findings);
            _Message = result.Outcome == BrowserOutcome.Conflict
                ? "The decision changed or the PR is busy. Refreshed authoritative data; your edit was not overwritten or resubmitted. Review before saving again."
                : confirmed ? _Stale ? "Decision saved, but refresh failed. Refresh before continuing; review did not advance. Approval does not publish findings."
                    : "Decision saved. Approval does not publish findings." : "Decision was not confirmed. Review authoritative data before editing again.";
        }
        else Fail(result.Outcome, "Decision was not confirmed. Refresh before editing again.");
    }
    private async Task BeforeRejectionNavigation(LocationChangingContext context)
    {
        if (_Saving) { context.PreventNavigation(); return; }
        if (!HasUnsaved) return;
        try
        {
            if (!await JS.InvokeAsync<bool>("confirm", "Discard unsaved decision and rejection reasons and leave this run? Saved decisions will not be undone.")) context.PreventNavigation();
        }
        catch (JSDisconnectedException) { context.PreventNavigation(); }
    }
    private async Task SaveBatchAsync(BatchFindingDecisionRequest request)
    {
        if (Busy || _Stale || _AuthenticationExpired || _Route is null || _Details is null
            || _Details.Status.Kind != RunKind.ReviewDraft || _Details.Status.State != RunState.Completed
            || request.HeadSha != _Details.ReviewedHeadSha || request.Selections.Count is < 1 or > FindingDecisionService.MaxBatchSize) return;
        // Validate the frozen request, not the mutable selection or current filters.
        if (request.Selections.Select(s => s.FindingId).Distinct(StringComparer.Ordinal).Count() != request.Selections.Count
            || request.Selections.Any(s => !_Details.Findings.Any(f => f.FindingId == s.FindingId && f.DecisionVersion == s.ExpectedVersion
                && _Workspace.DecisionBlockReason(f, request.HeadSha, false) is null) || _Workspace.Drafts.GetValueOrDefault(s.FindingId)?.Dirty == true)) return;
        var generation = _Generation;
        _Saving = true;
        var result = await Browser.SetBatchFindingDecisionsAsync(RunId, request, _Route.Token);
        if (!Current(generation)) return;
        _Saving = false;
        _History = null; _HistoryId = null;
        var structured = _Workspace.ApplyBatchResult(request, result);
        if (structured)
        {
            await RefreshAsync();
            if (!Current(generation)) return;
            _Message = _Workspace.Batch!.ErrorCode is null ? "Batch processed. Review per-finding outcomes; approval does not publish. Review did not advance."
                : "Batch stopped or rejected. Review per-finding outcomes and refresh before deciding again. Nothing is retried automatically.";
        }
        else
        {
            Fail(result.Outcome, "Batch decisions could not be confirmed. Refresh authoritative data before editing again. Nothing is retried automatically.");
            _Stale = true;
        }
    }
    private async Task PostAsync()
    {
        if (_Posting || _Publication.Confirmation is not { Selections.Count: > 0 } request || _Route is null || _AuthenticationExpired || _Stale || HeadChanged) return;
        var generation = _Generation;
        var id = RunId;
        _Posting = true;
        var result = await Browser.PublishSelectedDraftAsync(id, request, _Route.Token);
        if (!Current(generation)) return;
        _Posting = false;
        _Publication.ApplyPublication(request, result);
        if (result.Outcome is BrowserOutcome.Ok or BrowserOutcome.Conflict or BrowserOutcome.Invalid)
        {
            await RefreshAsync();
            if (!Current(generation)) return;
            _Message = result.Outcome == BrowserOutcome.Conflict
                ? "Publication conflict: approval or reviewed head may have changed. Refreshed data; nothing is automatically retried."
                : "Review the per-finding publication outcomes. Nothing is automatically retried.";
        }
        else
        {
            Fail(result.Outcome, "Publication could not be confirmed. An external comment may exist. Refresh for reconciliation; do not retry automatically.");
            _Stale = true;
        }
    }
    private async Task ReconcileAsync()
    {
        if (Busy || _AuthenticationExpired || _Route is null || _Publication.Unknown.Count == 0) return;
        var generation = _Generation;
        var id = RunId;
        var ct = _Route.Token;
        var chunks = _Publication.BeginReconciliation();
        BrowserOutcome? failure = null;
        _Reconciling = true;
        foreach (var chunk in chunks)
        {
            if (!Current(generation)) return;
            if (ct.IsCancellationRequested) { failure = BrowserOutcome.Cancelled; break; }
            var result = await Browser.ReconcileDraftAsync(id, new(chunk), ct);
            if (!Current(generation)) return;
            if (result.Outcome != BrowserOutcome.Ok || result.Value is not { } reconciliation)
            {
                failure = result.Outcome;
                break;
            }
            _Publication.ApplyReconciliation(chunk, reconciliation);
        }
        _Reconciling = false;
        if (_Publication.CompletedChunk && !ct.IsCancellationRequested
            && failure is not (BrowserOutcome.Unauthenticated or BrowserOutcome.Forbidden or BrowserOutcome.Cancelled))
        {
            await RefreshAsync();
            if (!Current(generation)) return;
        }
        if (failure is { } outcome)
            Fail(outcome, "Could not reconcile publication state. Outcomes remain unknown; no findings were reposted.");
        else
            _Message = _Publication.Unknown.Count > 0
                ? "No matching external thread was observed for some findings. Their outcomes remain unknown. Check the PR, reconcile again, or start a new draft; nothing was reposted."
                : "Publication state reconciled from existing threads. No findings were posted by reconciliation.";
    }

    private async Task HistoryAsync(string findingId)
    {
        if (Busy || _Stale || _AuthenticationExpired || _Route is null) return;
        var generation = _Generation;
        _HistoryLoading = true;
        _HistoryId = findingId;
        _History = null;
        var result = await Browser.GetFindingDecisionHistoryAsync(RunId, findingId, _Route.Token);
        if (!Current(generation)) return;
        _HistoryLoading = false;
        if (result.Outcome == BrowserOutcome.Ok) _History = result.Value;
        else Fail(result.Outcome, "Decision history is unavailable. No history has been inferred.");
    }
    private void Fail(BrowserOutcome outcome, string message)
    {
        if (outcome is BrowserOutcome.Unauthenticated or BrowserOutcome.Forbidden)
        {
            _AuthenticationExpired = true;
            _Publication.CancelConfirmation();
            _Refresh?.Stop();
            _Message = "Session expired or access denied. Log in again.";
        }
        else _Message = message;
    }
    public async ValueTask DisposeAsync()
    {
        if (_Disposed) return;
        _Disposed = true;
        _Route?.Cancel();
        if (_Refresh is not null) await _Refresh.DisposeAsync();
        await Task.WhenAll(_Retired);
        _Route?.Dispose();
    }
}

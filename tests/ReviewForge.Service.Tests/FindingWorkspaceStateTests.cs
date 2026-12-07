using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingWorkspaceStateTests
{
    private static RunFindingDto Row(string id, string severity, string file) => new(id,
        new("RULE", id, severity, "bug", "claim", null, null, new(file, 1, 2), false), null, null, false, null, 0, false, null, false, false);
    [Fact]
    public void Pending_scope_respects_filters_excludes_blocked_and_freezes_versions_without_selection()
    {
        var state = new FindingWorkspaceState { Severity = "high" };
        var a = Row("a", "high", "a.cs") with { CanDecide = true, DecisionVersion = 4 };
        var low = Row("low", "low", "b.cs") with { CanDecide = true };
        var approved = a with { FindingId = "approved", Decision = new(Guid.NewGuid(), "approved", "head", FindingDecisionState.Approved, null, "dashboard-session", DateTimeOffset.UtcNow, 2) };
        var blocked = a with { FindingId = "blocked", CanDecide = false };
        var dirty = a with { FindingId = "dirty" };
        state.Drafts["dirty"] = new(4, FindingDecisionState.Rejected, "keep") { Dirty = true };
        RunFindingDto[] rows = [a, low, approved, blocked, dirty];
        Assert.Equal(3, state.Pending(rows).Count);
        var request = state.SnapshotPending(rows, "head", false)!;
        Assert.Equal("a", Assert.Single(request.Selections).FindingId);
        Assert.Equal(4, request.Selections[0].ExpectedVersion);
        state.Search = "nothing";
        Assert.Single(request.Selections);
        Assert.Null(state.SnapshotPending(rows, "head", false));
        state.Search = "";
        Assert.Null(state.SnapshotPending(rows, "head", true));
        Assert.Null(state.SnapshotPending(rows, "", false));
        Assert.NotNull(state.PendingExclusion(dirty, "head"));
        Assert.NotNull(state.PendingExclusion(blocked, "head"));
        var tooMany = Enumerable.Range(0, 501).Select(i => a with { FindingId = i.ToString() }).ToArray();
        Assert.Contains("500", state.PendingBlockReason(tooMany, "head", false));
        Assert.Null(state.SnapshotPending(tooMany, "head", false));
        Assert.Equal("keep", state.Drafts["dirty"].Reason);
    }

    [Fact]
    public void Confirmed_decision_advances_in_snapshot_order_only_to_current_matching_pending()
    {
        var a = Row("a", "high", "a.cs"); var b = Row("b", "high", "b.cs"); var c = Row("c", "high", "c.cs");
        var state = new FindingWorkspaceState { FocusedId = "b" };
        state.AdvanceAfterSave("b", ["a", "b", "c"], [a, b, c]);
        Assert.Equal("c", state.FocusedId); Assert.False(state.Complete);
        state.AdvanceAfterSave("c", ["a", "b", "c"], [a, b, c]);
        Assert.Equal("a", state.FocusedId);
        state.Search = "not matched";
        state.AdvanceAfterSave("a", ["a", "b", "c"], [a, b, c]);
        Assert.True(state.Complete); Assert.Equal("a", state.FocusedId); Assert.Equal("not matched", state.Search);
        state.Advance = false; state.Complete = false;
        state.AdvanceAfterSave("a", ["a", "b"], [a, b]); Assert.Equal("a", state.FocusedId); Assert.False(state.Complete);
    }
    [Fact]
    public void Resetting_only_finding_to_pending_does_not_announce_exhaustion()
    {
        var finding = Row("a", "high", "a.cs");
        var state = new FindingWorkspaceState { FocusedId = "a" };
        state.AdvanceAfterSave("a", ["a"], [finding]);
        Assert.False(state.Complete);
        Assert.Equal("a", state.FocusedId);
    }

    [Fact]
    public void Decision_guard_is_shared_and_preserves_unsaved_or_conflicting_drafts()
    {
        var row = Row("a", "high", "a.cs") with { CanDecide = true };
        var state = new FindingWorkspaceState();
        Assert.Null(state.DecisionBlockReason(row, "head", false));
        Assert.NotNull(state.DecisionBlockReason(row, "head", true));
        Assert.NotNull(state.DecisionBlockReason(row, "", false));
        Assert.NotNull(state.DecisionBlockReason(row with { CanDecide = false }, "head", false));
        state.Drafts["a"] = new(99, FindingDecisionState.Rejected, "retained") { Dirty = true };
        Assert.NotNull(state.DecisionBlockReason(row, "head", false));
    }
    [Fact]
    public void Filters_order_and_range_use_identity_not_input_positions()
    {
        var a = Row("a", "high", "a.cs"); var b = Row("b", "critical", "z.cs"); var c = Row("c", "low", "c.cs");
        var state = new FindingWorkspaceState();
        RunFindingDto[] rows = [c, b, a];
        Assert.Equal(new[] { "b", "a", "c" }, state.Matching(rows).Select(f => f.FindingId));
        state.Sort = "file"; Assert.Equal("a", state.Matching(rows)[0].FindingId);
        state.Search = "RULE"; Assert.Equal(3, state.Matching(rows).Count);
        state.Search = "z.cs"; Assert.Equal("b", Assert.Single(state.Matching(rows)).FindingId);
        state.Search = ""; state.Severity = "critical"; Assert.Single(state.Matching(rows));
        state.Severity = "all"; state.Pipeline = "Unavailable"; Assert.Equal(3, state.Matching(rows).Count);
        state.Publication = "Unknown"; Assert.Empty(state.Matching(rows));
        state.Publication = "Previously known"; Assert.Empty(state.Matching(rows));
        state.Publication = "all"; state.Decision = "Pending"; Assert.Equal(3, state.Matching(rows).Count);
        state.FocusedId = "gone"; state.Reconcile(rows); Assert.Equal("c", state.FocusedId);
        state.Reconcile([]); Assert.Null(state.FocusedId);
        Assert.Null(FindingWorkspaceState.Payload(a with { Candidate = null }));
        Assert.Equal("Pipeline-accepted", FindingWorkspaceState.PipelineLabel(a with { AcceptedFinding = a.Candidate }));
        Assert.Equal("Pipeline-rejected", FindingWorkspaceState.PipelineLabel(a with { Evidence = new(FindingValidationStatus.Rejected, "", "", FindingVerificationStatus.Rejected, "", null, "") }));
        foreach (var severity in new[] { "medium", "info", "other" }) Assert.Single(new FindingWorkspaceState().Matching([Row("x", severity, "x")]));
    }
}

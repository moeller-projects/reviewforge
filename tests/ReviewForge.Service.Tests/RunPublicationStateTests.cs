using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class RunPublicationStateTests
{
    private static RunFindingDto Finding(string id) => new(id, null, null, null, false,
        new(Guid.NewGuid(), id, "head", FindingDecisionState.Approved, null, "dashboard-session", DateTimeOffset.UtcNow, 7),
        7, false, null, true, true);
    private static RunDetailsResponse Details(params RunFindingDto[] findings) => new(
        new(Guid.NewGuid(), new("org", "project", "repo", 1), RunState.Completed, null, DateTimeOffset.UtcNow, RunKind.ReviewDraft),
        "head", true, null, findings);

    [Fact]
    public void Preparation_freezes_run_wide_versions_and_readable_exclusions_without_changing_workspace()
    {
        var state = new RunPublicationState();
        var workspace = new FindingWorkspaceState { Search = "nothing" };
        workspace.Drafts["dirty"] = new(7, FindingDecisionState.Rejected, "keep") { Dirty = true };
        var details = Details(Finding("approved"), Finding("hidden"), Finding("dirty"), Finding("unknown") with { PublicationUnknown = true });
        state.Observe(details.Findings);
        state.Prepare(details, workspace);
        var confirmation = Assert.IsType<PublishSelectedDraftRequest>(state.Confirmation);
        Assert.Equal("head", confirmation.HeadSha);
        Assert.Equal(new[] { new PublishFindingSelection("approved", 7), new PublishFindingSelection("hidden", 7) }, confirmation.Selections);
        Assert.Equal(4, state.Preview.Count);
        Assert.Equal("Unsaved decision draft", state.Preview.Single(p => p.FindingId == "dirty").ExclusionReason);
        Assert.StartsWith("Unknown publication outcome", state.Preview.Single(p => p.FindingId == "unknown").ExclusionReason);
        workspace.Search = "approved";
        details = details with { ReviewedHeadSha = "changed", Findings = [Finding("later")] };
        Assert.Same(confirmation, state.Confirmation);
        Assert.Equal("head", confirmation.HeadSha);
        Assert.Equal(7, confirmation.Selections![0].ExpectedDecisionVersion);
        Assert.Equal("keep", workspace.Drafts["dirty"].Reason);
        state.CancelConfirmation();
        Assert.Null(state.Confirmation);
        state.Prepare(Details(), workspace);
        Assert.Null(state.Confirmation);
        state.Prepare(details with { ReviewedHeadSha = null }, workspace);
        Assert.Null(state.Confirmation);
    }

    [Theory]
    [InlineData("head", false)]
    [InlineData("HEAD", false)]
    [InlineData(null, false)]
    [InlineData("changed", true)]
    public void Publication_eligibility_preserves_observed_head_and_read_only_guards(string? currentHead, bool changed)
    {
        var state = new RunPublicationState();
        var workspace = new FindingWorkspaceState();
        var finding = Finding("a");
        var details = Details(finding) with { Source = new(null, null, null, currentHead, null, false, null) };
        Assert.Equal(changed, RunPublicationState.HeadChanged(details));
        Assert.Equal(changed ? "Reviewed head changed" : null, state.Exclusion(details, workspace, finding));
        Assert.Equal("Reviewed head unavailable", state.Exclusion(details with { ReviewedHeadSha = null }, workspace, finding));
        Assert.Equal("Read-only run", state.Exclusion(Details(finding) with { Status = details.Status with { Kind = RunKind.Review } }, workspace, finding));
        Assert.Equal("Read-only run", state.Exclusion(Details(finding) with { Status = details.Status with { State = RunState.Failed } }, workspace, finding));
        Assert.False(RunPublicationState.HeadChanged(null));
        state.Prepare(details, workspace);
        Assert.Equal(!changed, state.Confirmation is not null);
    }

    [Fact]
    public void Unknown_transport_outcomes_survive_absent_or_unpublished_reads_until_posted_is_observed()
    {
        var state = new RunPublicationState();
        var request = new PublishSelectedDraftRequest("head", [new("a", 7), new("b", 7)]);
        state.ApplyPublication(request, new(BrowserOutcome.NetworkError));
        state.Observe([]);
        state.Observe([Finding("a"), Finding("b")]);
        Assert.Equal(new[] { "a", "b" }, state.Unknown.Order());
        state.Observe([Finding("a") with { Published = true, PublicationUnknown = true }]);
        Assert.Equal("b", Assert.Single(state.Unknown));
        state.ApplyPublication(request, new(BrowserOutcome.Conflict, new(false, "partial", [new("c", PublishFindingStatus.Unknown)])));
        Assert.Equal(new[] { "b", "c" }, state.Unknown.Order());
        Assert.Equal("partial", state.Result!.ErrorCode);
    }

    [Fact]
    public void Reconciliation_freezes_fair_chunks_accumulates_only_requested_results_and_keeps_partial_outcomes()
    {
        var state = new RunPublicationState();
        var findings = Enumerable.Range(0, 201).Select(i => Finding($"f{i:D3}") with { PublicationUnknown = true }).ToArray();
        state.Observe(findings);
        var chunks = state.BeginReconciliation();
        Assert.Equal(new[] { 100, 100, 1 }, chunks.Select(c => c.Length));
        Assert.Equal(findings.Select(f => f.FindingId), chunks.SelectMany(c => c));
        Assert.False(state.CompletedChunk);
        state.ApplyReconciliation(chunks[0], new(false, "first-error", [new("f000", PublishFindingStatus.Unknown), new("f001", PublishFindingStatus.AlreadyPosted), new("f200", PublishFindingStatus.AlreadyPosted)]));
        Assert.True(state.CompletedChunk);
        Assert.Equal(2, state.Result!.Findings.Count);
        Assert.Contains("f200", state.Unknown);
        Assert.DoesNotContain("f001", state.Unknown);
        state.ApplyReconciliation(chunks[1], new(true, "later-error", [new("f100", PublishFindingStatus.AlreadyPosted)]));
        Assert.False(state.Result.Accepted);
        Assert.Equal("first-error", state.Result.ErrorCode);
        Assert.Equal(3, state.Result.Findings.Count);
        var previous = state.Result;
        var next = state.BeginReconciliation();
        Assert.False(state.CompletedChunk);
        Assert.Same(previous, state.Result); // A failed first read keeps the last completed outcomes visible.
        Assert.Equal(199, next.Sum(c => c.Length));
        state.ApplyReconciliation(next[0], new(true, null, [new("f000", PublishFindingStatus.AlreadyPosted)]));
        Assert.True(state.Result.Accepted);
        Assert.Null(state.Result.ErrorCode);
        Assert.Single(state.Result.Findings);
        Assert.DoesNotContain("f000", state.Unknown);
    }
}

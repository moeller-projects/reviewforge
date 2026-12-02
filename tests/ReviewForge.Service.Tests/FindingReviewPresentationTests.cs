using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingReviewPresentationTests
{
    private static RunFindingDto Finding(string id = "a", string severity = "high", string path = "src/One/File.cs") => new(id,
        new("RULE", "Finding " + id, severity, "bug", "Description", "first\r\n\r\n<script>third</script>", "Suggested\n  direction",
            new(path, 80, 81), false), null,
        new(FindingValidationStatus.Accepted, "anchor in diff", "validator", FindingVerificationStatus.Confirmed, "confirmed", "Verifier explanation", "read-only"),
        false, null, 0, false, null, true, true);

    [Theory]
    [InlineData("critical", "critical")]
    [InlineData("HIGH", "high")]
    [InlineData("medium", "medium")]
    [InlineData("low", "low")]
    [InlineData("info", "info")]
    [InlineData("unexpected", "unknown")]
    public async Task Rows_have_bounded_severity_classes_and_distinct_focus_and_selection(string severity, string expected)
    {
        await using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var state = new FindingWorkspaceState { FocusedId = "a", Sort = "file" };
        state.Selected.Add("b");
        var view = c.Render<FindingQueue>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Finding(severity: severity), Finding("b", path: "src/Two/File.cs") }));
        var rows = view.FindAll(".finding-row");
        Assert.Contains("severity-" + expected, rows[0].ClassList);
        Assert.Contains("focused", rows[0].ClassList);
        Assert.DoesNotContain("selected", rows[0].ClassList);
        Assert.Contains("selected", rows[1].ClassList);
        Assert.Equal("src/One/File.cs:80", rows[0].QuerySelector(".finding-location .sr-only")!.TextContent);
        Assert.Equal("src/Two/File.cs:80", rows[1].QuerySelector(".finding-location .sr-only")!.TextContent);
        Assert.Contains("File.cs:80", rows[0].TextContent);
        Assert.DoesNotContain("Technically eligible", rows[0].TextContent);
    }

    [Theory]
    [InlineData(true, false, "Posted")]
    [InlineData(false, false, "Unpublished")]
    [InlineData(null, false, "Unknown / legacy")]
    [InlineData(false, true, "Unknown — reconcile before any retry")]
    public async Task Status_region_keeps_verification_decision_and_publication_independent(bool? posted, bool unknown, string expected)
    {
        await using var c = new BunitContext();
        var row = Finding() with { Published = posted, PublicationUnknown = unknown };
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, row).Add(x => x.HeadSha, "reviewed"));
        var status = view.Find(".finding-status");
        Assert.Equal("Confirmed", status.QuerySelector("[data-verification-status]")!.TextContent);
        Assert.Equal("Pending", status.QuerySelector("[data-decision-status]")!.TextContent);
        Assert.Equal(expected, status.QuerySelector("[data-publication-status]")!.TextContent);
        Assert.Contains("reviewed", status.TextContent);
    }

    [Theory]
    [InlineData(FindingVerificationStatus.Confirmed)]
    [InlineData(FindingVerificationStatus.Deterministic)]
    [InlineData(FindingVerificationStatus.Unverified)]
    [InlineData(FindingVerificationStatus.Rejected)]
    [InlineData(FindingVerificationStatus.Failed)]
    [InlineData(null)]
    public async Task Status_region_does_not_infer_verification(FindingVerificationStatus? verification)
    {
        await using var c = new BunitContext();
        var row = Finding();
        row = row with { Evidence = verification is null ? null : row.Evidence! with { Verification = verification.Value } };
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, row));
        Assert.Equal(verification?.ToString() ?? "Unavailable", view.Find("[data-verification-status]").TextContent);
    }

    [Fact]
    public async Task Colliding_path_suffixes_keep_the_full_distinguishing_path_visible()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var view = c.Render<FindingQueue>(p => p.Add(x => x.State, new FindingWorkspaceState { FocusedId = "a" })
            .Add(x => x.HeadSha, "head").Add(x => x.Findings, new[] {
                Finding(path: "src/Auth/Models/User.cs"), Finding("b", path: "src/Billing/Models/User.cs") }));
        var locations = view.FindAll(".finding-location [aria-hidden='true']");
        Assert.Contains("Auth/Models/User.cs", locations[0].TextContent);
        Assert.Contains("Billing/Models/User.cs", locations[1].TextContent);
    }

    [Fact]
    public async Task Missing_payload_and_unknown_publication_are_not_styled_as_known_or_unpublished()
    {
        await using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var row = Finding() with { Candidate = null, Evidence = null, Published = null, PublicationUnknown = true, PreviouslyKnown = true };
        var view = c.Render<FindingQueue>(p => p.Add(x => x.State, new FindingWorkspaceState { FocusedId = "a" })
            .Add(x => x.HeadSha, "head").Add(x => x.Findings, new[] { row }));
        Assert.Contains("severity-unknown", view.Find(".finding-row").ClassList);
        Assert.Contains("Finding payload unavailable", view.Find(".finding-row").TextContent);
        Assert.Contains("Unknown", view.Find(".finding-row").TextContent);
        Assert.Contains("Previously known", view.Find(".finding-row").TextContent);
        Assert.DoesNotContain("Unpublished", view.Find(".finding-row").TextContent);
    }
}

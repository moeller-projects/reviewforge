using Bunit;
using Microsoft.AspNetCore.Components.Web;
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
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, state).Add(x => x.HeadSha, "head")
            .Add(x => x.Findings, new[] { Finding(severity: severity), Finding("b", path: "src/Two/File.cs") }));
        var rows = view.FindAll(".board-card");
        Assert.Contains("severity-" + expected, rows[0].ClassList);
        Assert.Contains("focused", rows[0].ClassList);
        Assert.DoesNotContain("selected", rows[0].ClassList);
        Assert.DoesNotContain("focused", rows[1].ClassList);
        Assert.Equal("src/One/File.cs:80", rows[0].QuerySelector(".finding-location")!.TextContent);
        Assert.Equal("src/Two/File.cs:80", rows[1].QuerySelector(".finding-location")!.TextContent);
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
        view.Find("[role='tab'][data-finding-tab='Evidence']").Click();
        Assert.Contains("reviewed", view.Find("[role='tabpanel']:not([hidden])").TextContent);
    }

    [Theory]
    [InlineData(FindingComparisonStatus.NoMatch)]
    [InlineData(FindingComparisonStatus.Duplicate)]
    public async Task Discussion_comparison_status_is_in_the_status_strip_with_details_in_the_finding(FindingComparisonStatus comparison)
    {
        await using var c = new BunitContext();
        var row = Finding() with { Comparison = new("head", comparison, [42], "Comparison explanation", DateTimeOffset.UtcNow) };
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, row));
        Assert.Equal(comparison.ToString(), view.Find(".finding-status [data-comparison-status]").TextContent);
        Assert.Single(view.FindAll("[data-comparison-status]"));
        Assert.Contains("Comparison explanation", view.Find(".finding-comparison").TextContent);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    [InlineData(null, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    public async Task Only_known_posted_publication_status_links_directly_to_the_thread(bool? posted, bool unknown, bool parentUnknown, bool linked)
    {
        await using var c = new BunitContext();
        var row = Finding() with { Published = posted, PublicationUnknown = unknown, ThreadId = 42 };
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, row).Add(x => x.PublicationUnknown, parentUnknown)
            .Add(x => x.BrowserUrl, "https://example.com/pr?x=1"));
        var status = view.Find("[data-publication-status]");
        var links = status.QuerySelectorAll("a");
        Assert.Equal(linked ? 1 : 0, links.Length);
        if (linked)
        {
            Assert.Equal("Posted", links[0].TextContent);
            Assert.Equal("https://example.com/pr?x=1&discussionId=42", links[0].GetAttribute("href"));
            Assert.Equal("noopener noreferrer", links[0].GetAttribute("rel"));
            Assert.Equal("_blank", links[0].GetAttribute("target"));
        }
        Assert.DoesNotContain("Open thread", view.Markup);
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
    public async Task Finding_tabs_show_one_panel_keep_decisions_visible_and_load_history_only_when_requested()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var requested = new List<string>();
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, Finding()).Add(x => x.HeadSha, "reviewed")
            .Add(x => x.OnHistory, id => requested.Add(id)));
        Assert.Equal(3, view.FindAll("[role='tab']").Count);
        Assert.Equal("Finding", view.Find("[role='tab'][aria-selected='true']").TextContent.Trim());
        Assert.Single(view.FindAll("[role='tabpanel']:not([hidden])"));
        Assert.Empty(view.FindAll("details"));
        Assert.Empty(requested);
        view.Find("[data-finding-tab='Evidence']").Click();
        Assert.Contains("Verifier explanation", view.Find("[role='tabpanel']:not([hidden])").TextContent);
        Assert.Empty(requested);
        view.Find("[data-finding-tab='History']").Click();
        Assert.Equal("a", Assert.Single(requested));
        Assert.Single(view.FindAll("[role='tabpanel']:not([hidden])"));
        Assert.Null(view.Find(".finding-decision-editor").Closest("[hidden]"));
        view.Find("[data-finding-tab='History']").Click();
        Assert.Single(requested);
        view.Render(p => p.Add(x => x.History, new FindingDecisionHistoryResponse([])));
        view.Find("[data-finding-tab='Finding']").Click();
        view.Find("[data-finding-tab='History']").Click();
        Assert.Single(requested);
        Assert.Contains("No saved decisions", view.Find("[role='tabpanel']:not([hidden])").TextContent);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task History_tab_does_not_start_a_read_when_disabled_or_already_loading(bool disabled, bool loading)
    {
        await using var c = new BunitContext();
        var requested = new List<string>();
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, Finding()).Add(x => x.Disabled, disabled)
            .Add(x => x.HistoryLoading, loading).Add(x => x.OnHistory, id => requested.Add(id)));
        view.Find("[data-finding-tab='History']").Click();
        Assert.Empty(requested);
    }

    [Theory]
    [InlineData("ArrowRight", "Evidence")]
    [InlineData("ArrowLeft", "History")]
    [InlineData("End", "History")]
    [InlineData("Home", "Finding")]
    [InlineData("Tab", "Finding")]
    public async Task Finding_tabs_support_keyboard_navigation(string key, string expected)
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, Finding()));
        await view.Find("[role='tab'][aria-selected='true']").KeyDownAsync(new KeyboardEventArgs { Key = key });
        Assert.Equal(expected, view.Find("[role='tab'][aria-selected='true']").TextContent.Trim());
        Assert.Equal("0", view.Find("[role='tab'][aria-selected='true']").GetAttribute("tabindex"));
    }

    [Fact]
    public async Task Colliding_path_suffixes_keep_the_full_distinguishing_path_visible()
    {
        await using var c = new BunitContext(); c.JSInterop.Mode = JSRuntimeMode.Loose;
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, new FindingWorkspaceState { FocusedId = "a" })
            .Add(x => x.HeadSha, "head").Add(x => x.Findings, new[] {
                Finding(path: "src/Auth/Models/User.cs"), Finding("b", path: "src/Billing/Models/User.cs") }));
        var locations = view.FindAll(".finding-location");
        Assert.Contains("Auth/Models/User.cs", locations[0].TextContent);
        Assert.Contains("Billing/Models/User.cs", locations[1].TextContent);
    }

    [Fact]
    public async Task Missing_payload_and_unknown_publication_are_not_styled_as_known_or_unpublished()
    {
        await using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var row = Finding() with { Candidate = null, Evidence = null, Published = null, PublicationUnknown = true, PreviouslyKnown = true };
        var view = c.Render<FindingWorkspace>(p => p.Add(x => x.State, new FindingWorkspaceState { FocusedId = "a" })
            .Add(x => x.HeadSha, "head").Add(x => x.Findings, new[] { row }));
        Assert.Contains("severity-unknown", view.Find(".board-card").ClassList);
        Assert.Contains("Finding payload unavailable", view.Find(".board-card").TextContent);
        Assert.Contains("Unknown", view.Find(".board-card").TextContent);
        Assert.Contains("Previously known", view.Find(".board-card").TextContent);
        Assert.DoesNotContain("Unpublished", view.Find(".board-card").TextContent);
    }
}

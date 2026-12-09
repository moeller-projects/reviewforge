using Bunit;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class FindingEvidenceTests
{
    private static FindingPayloadDto Payload(string? snippet, FindingAnchor? anchor = null) => new("RULE", "A finding", "high", "bug",
        "A readable claim", snippet, "Suggested\n  direction <script>literal</script>", anchor, false);

    [Theory]
    [InlineData("one\r\n\r\n<script>three</script>", "1\n2\n3")]
    [InlineData("one\rtwo\r", "1\n2\n3")]
    [InlineData("", "1")]
    public async Task Snippet_gutter_is_relative_and_preserves_encoded_copyable_text(string snippet, string numbers)
    {
        await using var c = new BunitContext();
        var view = c.Render<FindingEvidence>(p => p.Add(x => x.Payload, Payload(snippet, new("src/File.cs", 80, 81))));
        Assert.Equal("RULE", view.Find(".finding-eyebrow [data-triggering-rule]").TextContent);
        Assert.Equal(numbers, view.Find(".snippet-gutter").TextContent);
        Assert.Equal("true", view.Find(".snippet-gutter").GetAttribute("aria-hidden"));
        Assert.Contains("Snippet-relative", view.Find(".snippet-caption").TextContent);
        Assert.Contains("src/File.cs:80–81", view.Find(".code-heading").TextContent);
        Assert.Equal(snippet.Replace("\r\n", "\n").Replace('\r', '\n'), view.Find(".finding-snippet code").TextContent);
        Assert.Empty(view.FindAll("script"));
        Assert.DoesNotContain("80", view.Find(".snippet-gutter").TextContent);
        Assert.Contains("Suggested\n  direction <script>literal</script>", view.Find(".finding-suggestion").TextContent);
        Assert.Empty(view.FindAll(".finding-suggestion pre"));
    }

    [Theory]
    [InlineData(FindingLikelihood.Unknown)]
    [InlineData(FindingLikelihood.Expected)]
    [InlineData(FindingLikelihood.Plausible)]
    [InlineData(FindingLikelihood.Theoretical)]
    public async Task Likelihood_is_visible_without_changing_the_default_decision(FindingLikelihood likelihood)
    {
        await using var c = new BunitContext();
        var verification = likelihood == FindingLikelihood.Theoretical ? FindingVerificationStatus.Unverified : FindingVerificationStatus.Confirmed;
        var evidence = new FindingEvidenceDto(FindingValidationStatus.Accepted, "valid", "validator",
            verification, "evidence", "Mechanism evidence", "verifier", likelihood, "Input <script>literal</script>");
        var finding = new RunFindingDto("finding", Payload(null), Payload(null), evidence, false, null, 0, false, null, true, true);
        var drafts = new Dictionary<string, FindingEditorDraft>();
        var view = c.Render<RunFindingCard>(p => p.Add(x => x.Finding, finding).Add(x => x.HeadSha, "head").Add(x => x.Drafts, drafts));
        Assert.Equal(likelihood.ToString(), view.Find("[data-likelihood]").TextContent);
        Assert.Equal(verification.ToString(), view.Find("[data-verification-status]").TextContent);
        Assert.Contains("Input <script>literal</script>", view.Find("[data-finding-trigger]").TextContent);
        Assert.Empty(view.FindAll("script"));
        Assert.Equal(FindingDecisionState.Pending, drafts["finding"].State);
        Assert.False(drafts["finding"].Dirty);
        Assert.True(finding.PublicationEligible);

        var decision = new FindingDecisionDto(Guid.NewGuid(), "finding", "head", FindingDecisionState.Approved, null,
            "dashboard-session", DateTimeOffset.UtcNow, 1);
        view.Render(p => p.Add(x => x.Finding, finding with { Decision = decision, DecisionVersion = 1 }));
        Assert.Equal(FindingDecisionState.Approved, drafts["finding"].State);
    }

    [Fact]
    public async Task Missing_snippets_and_downgraded_locations_remain_explicit()
    {
        await using var c = new BunitContext();
        var view = c.Render<FindingEvidence>(p => p.Add(x => x.Payload, Payload(null) with { AnchorDowngraded = true }));
        Assert.Empty(view.FindAll(".code-panel"));
        Assert.Contains("Location unavailable", view.Markup);
        Assert.Contains("anchor downgraded", view.Markup);
        view.Render(p => p.Add(x => x.Payload, (FindingPayloadDto?)null));
        Assert.Contains("payload unavailable", view.Markup);
    }
}

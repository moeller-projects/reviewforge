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

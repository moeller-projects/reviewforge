using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FindingPublicationTests
{
    private static readonly Guid RunId = Guid.NewGuid();
    private static RichFinding Finding() => new()
    {
        RuleId = "bug", Title = "Crash", Severity = "high", Category = "bug",
        Description = "Missing null guard", DedupeKey = "key", Anchor = new("a.cs", 3, 3),
    };

    [Fact]
    public void Publication_identity_includes_impact_occurrence_and_evidence_but_not_comparison_or_transient_marker()
    {
        var finding = Finding();
        var marker = FindingPublication.Marker(RunId, "head", finding);
        finding.PublicationMarker = marker;
        finding.Comparison = new("head", FindingComparisonStatus.Uncertain, [7], "uncertain", DateTimeOffset.UtcNow);
        Assert.Equal(marker, FindingPublication.Marker(RunId, "head", finding));
        Assert.Equal(marker, FindingPublication.Marker(RunId, "HEAD", finding));
        Assert.NotEqual(marker, FindingPublication.Marker(Guid.NewGuid(), "head", finding));
        Assert.NotEqual(marker, FindingPublication.Marker(RunId, "new-head", finding));
        Assert.NotEqual(marker, FindingPublication.Marker(RunId, "head", finding with { Description = "Also exposes another tenant's data" }));
        Assert.NotEqual(marker, FindingPublication.Marker(RunId, "head", finding with { Anchor = new("a.cs", 8, 8) }));
        Assert.NotEqual(marker, FindingPublication.Marker(RunId, "head", finding with { Snippet = "new evidence" }));
        Assert.DoesNotContain("PublicationMarker", JsonSerializer.Serialize(finding));
        Assert.Contains(marker, CommentFormatter.FormatFinding(finding));
    }

    [Theory]
    [InlineData("human", false)]
    [InlineData("other-bot", true)]
    [InlineData("our-bot", false)]
    [InlineData("our-bot", true)]
    public void Only_our_bot_can_prove_publication_or_own_an_update_target(string author, bool isBot)
    {
        var finding = Finding();
        var thread = new ReviewThread(7, "key", ReviewThreadStatus.Active,
            [new(author, author, isBot, CommentFormatter.WithBotPreamble(FindingPublication.Marker(RunId, "head", finding)), DateTimeOffset.UtcNow)]);
        var owned = author == "our-bot" && isBot;
        Assert.Equal(owned, FindingPublication.FindPosted([thread], RunId, "head", finding, "our-bot") is not null);
        Assert.Equal(owned, FindingPublication.FindUpdateTarget([thread], finding, "our-bot") is not null);
        Assert.Null(FindingPublication.FindUpdateTarget([thread with { Status = ReviewThreadStatus.Closed }], finding, "our-bot"));
        Assert.Null(FindingPublication.FindPosted([thread], RunId, "different-head", finding, "our-bot"));
    }
}

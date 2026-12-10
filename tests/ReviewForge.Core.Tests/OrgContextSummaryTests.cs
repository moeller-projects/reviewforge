using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class OrgContextSummaryTests
{
    [Fact]
    public void Summary_organization_line_requires_usage_and_survives_empty_review_summary()
    {
        var result = new ReviewResult { Narrative = new(), Findings = [], Uncertainties = [] };
        var diagnostic = new OrgContextDiagnostic(1, DateTimeOffset.UtcNow, 2, 1, 0, ["Project/Repo"]);
        var plain = CommentFormatter.FormatSummary(result, [], [], ReviewKind.Full);
        Assert.DoesNotContain("Organization context", plain);
        Assert.Equal(plain, CommentFormatter.FormatSummary(result, [], [], ReviewKind.Full, orgContext: diagnostic with { Searches = 0 }));
        var used = CommentFormatter.FormatSummary(result, [], [], ReviewKind.Full, orgContext: diagnostic);
        Assert.Contains("### Review summary", used);
        Assert.Contains("Organization context: searched 2 times", used);
        Assert.Contains("cited Project/Repo", used);
    }
}

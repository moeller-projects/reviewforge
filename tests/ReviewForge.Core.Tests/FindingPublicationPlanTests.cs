using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FindingPublicationPlanTests
{
    private static RichFinding Finding(string key, FindingComparisonStatus? comparison = null) => new()
    {
        RuleId = "rule", DedupeKey = key, Title = key, Description = "detail", Severity = "high",
        Category = "bug", Anchor = new("a.cs", 3, 3),
        Comparison = comparison is { } status ? new("head", status, [7], "evidence", DateTimeOffset.UtcNow) : null,
    };

    private static ReviewThread Thread(string key, int id, ReviewThreadStatus status = ReviewThreadStatus.Active,
        string author = "bot") => new(id, key, status,
        [new ThreadComment(author, author, author == "bot", "old finding", DateTimeOffset.UtcNow)]);

    [Fact]
    public void Separates_legacy_reconciliation_regressions_semantic_updates_and_fresh_posts_without_mutation()
    {
        var legacy = Finding("legacy");
        var regression = Finding("regression");
        var update = Finding("update", FindingComparisonStatus.Uncertain);
        var human = Finding("human", FindingComparisonStatus.NoMatch);
        var duplicate = Finding("duplicate", FindingComparisonStatus.Duplicate);
        var fresh = Finding("fresh");
        var findings = new[] { legacy, regression, update, human, duplicate, fresh };
        var threads = new[] { Thread("legacy", 1), Thread("regression", 2, ReviewThreadStatus.Fixed),
            Thread("update", 3), Thread("human", 4, author: "human"), Thread("duplicate", 5) };

        var plan = FindingPublicationPlan.Create(findings, threads, new HashSet<string> { "regression" },
            Guid.NewGuid(), "head", "bot");

        Assert.Equal([human, fresh], plan.ToPost);
        Assert.Equal([update], plan.Updates);
        Assert.Equal(("legacy", 1), Assert.Single(plan.LegacyLiveThreads));
        Assert.Equal(2, plan.RegressedThreadIds["regression"]);
        Assert.Empty(plan.LiveFixedReplies);
        Assert.All(findings, finding => Assert.Null(finding.PublicationMarker));
        Assert.Equal(ReviewThreadStatus.Fixed, threads[1].Status);
    }

    [Fact]
    public void Legacy_fix_replies_to_the_live_thread_but_compared_suggestion_gets_a_fresh_anchor()
    {
        var legacy = Finding("legacy");
        legacy.AppliedFix = new("legacy", new("a.cs", 5, 5, "fixed", "reason"));
        var compared = Finding("compared", FindingComparisonStatus.NoMatch);
        compared.AppliedFix = new("compared", new("a.cs", 5, 5, "fixed", "reason"));
        var threads = new[] { Thread("legacy", 1, ReviewThreadStatus.WontFix), Thread("legacy", 2), Thread("compared", 3) };

        var plan = FindingPublicationPlan.Create([legacy, compared], threads, new HashSet<string>(),
            Guid.NewGuid(), "head", "bot");

        Assert.Equal([compared], plan.ToPost);
        Assert.Empty(plan.Updates);
        var reply = Assert.Single(plan.LiveFixedReplies);
        Assert.Equal("legacy", reply.Key);
        Assert.Equal(2, reply.ThreadId);
        Assert.Equal(FixCommentFormatter.FormatFixedFinding(legacy, legacy.AppliedFix), reply.Body);
        Assert.Equal(3, legacy.Anchor!.StartLine);
        Assert.Equal(3, compared.Anchor!.StartLine);
    }

    [Fact]
    public void Actual_marker_is_reconciled_even_on_a_closed_thread_instead_of_posting_again()
    {
        var runId = Guid.NewGuid();
        var finding = Finding("key", FindingComparisonStatus.NoMatch);
        var marker = FindingPublication.Marker(runId, "head", finding);
        var thread = Thread("key", 7, ReviewThreadStatus.Closed) with
        { Comments = [new("bot", "bot", true, marker, DateTimeOffset.UtcNow)] };

        var plan = FindingPublicationPlan.Create([finding], [thread], new HashSet<string>(), runId, "head", "bot");

        Assert.Equal([finding], plan.Updates);
        Assert.Empty(plan.ToPost);
        Assert.Empty(plan.LegacyLiveThreads);
        Assert.Empty(plan.RegressedThreadIds);
    }
}

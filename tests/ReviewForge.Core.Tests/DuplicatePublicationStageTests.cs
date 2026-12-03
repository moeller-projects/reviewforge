using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class DuplicatePublicationStageTests
{
    [Theory]
    [InlineData(FindingDuplicateStatus.Duplicate, 0)]
    [InlineData(FindingDuplicateStatus.Uncertain, 1)]
    [InlineData(FindingDuplicateStatus.NoMatch, 1)]
    public async Task Automated_publication_suppresses_only_clear_duplicates(FindingDuplicateStatus status, int expectedPosts)
    {
        var source = new FakePullRequestSource();
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Crash", Severity = "high",
            Category = "bug", Description = "Missing null check", Anchor = new("a.cs", 3, 3) };
        using var ctx = new ReviewContext(new("org", "project", "repo", 1), DateTimeOffset.UtcNow)
        {
            Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User },
            Validation = new() { AcceptedFindings = [finding] },
            Reasoning = new() { Result = new() { Findings = [finding], Narrative = new(), Uncertainties = [] } },
        };
        var findingId = Assert.Single(ctx.SnapshotFindingObservations()).Id.ToString("N");
        ctx.DuplicateCandidates = [new(findingId, finding)];
        ctx.DuplicateAssessments = [new(ctx.RunId, findingId, source.Pr.SourceCommitSha, status, [7], "Same defect", DateTimeOffset.UtcNow)];
        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(expectedPosts, source.PostedFindings.Count);
        Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(expectedPosts, ctx.Published.NewlyPostedThreadIds.Count);
    }
}

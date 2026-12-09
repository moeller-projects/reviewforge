using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Templates;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class LikelihoodPublicationTests
{
    private static RichFinding Finding(FindingLikelihood likelihood) => new()
    {
        RuleId = "general.other", Title = "Unusual input", Severity = "low", Category = "bug", Description = "Claim",
        Anchor = new("code.cs", 3, 3), DedupeKey = "edge", Likelihood = likelihood, Trigger = "caller.cs:4 with empty input",
    };

    private static ReviewContext Context(FakePullRequestSource source, RichFinding finding) => new(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
    {
        Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User, Threads = source.Threads },
        Validation = new() { AcceptedFindings = [finding] },
        Reasoning = new() { Result = new() { Narrative = new(), Findings = [finding], Uncertainties = [] } },
    };

    [Theory]
    [InlineData(FindingLikelihood.Unknown, false, "### 🤔 Unusual input (<small>`low` / `general.other` / `bug`</small>)")]
    [InlineData(FindingLikelihood.Expected, false, "### 🤔 👣 Unusual input (<small>`low` / `Expected` / `general.other` / `bug`</small>)")]
    [InlineData(FindingLikelihood.Plausible, false, "### 🤔 🔎 Unusual input (<small>`low` / `Plausible` / `general.other` / `bug`</small>)")]
    [InlineData(FindingLikelihood.Theoretical, false, "### 🤔 💭 Unusual input (<small>`low` / `Theoretical` / `general.other` / `bug`</small>)")]
    [InlineData(FindingLikelihood.Theoretical, true, "### 🤔 💭 ⚠️ regressed: Unusual input (<small>`low` / `Theoretical` / `general.other` / `bug`</small>)")]
    public void Ordinary_comment_heading_combines_icons_and_metadata(FindingLikelihood likelihood, bool regression, string heading)
    {
        var body = CommentFormatter.FormatFinding(Finding(likelihood) with { IsRegression = regression });
        Assert.StartsWith(CommentFormatter.BotPreamble, body);
        Assert.Contains(heading + "\n\nClaim", body);
        Assert.DoesNotContain("Likelihood:", body);
        Assert.DoesNotContain("caller.cs:4", body);
        Assert.DoesNotContain("Edge case", body);
    }

    [Theory]
    [InlineData(FindingLikelihood.Unknown, "", "")]
    [InlineData(FindingLikelihood.Expected, "👣", "Expected")]
    [InlineData(FindingLikelihood.Plausible, "🔎", "Plausible")]
    [InlineData(FindingLikelihood.Theoretical, "💭", "Theoretical")]
    public void Render_model_exposes_likelihood_icon_separately_from_label(FindingLikelihood likelihood, string icon, string label)
    {
        var renderer = new ScribanTextTemplateRenderer(_ => "{{ likelihood_icon }}|{{ likelihood }}");
        Assert.Equal($"{icon}|{label}", CommentFormatter.FormatFinding(Finding(likelihood), renderer: renderer));
    }

    [Theory]
    [InlineData(FindingLikelihood.Unknown, true)]
    [InlineData(FindingLikelihood.Expected, true)]
    [InlineData(FindingLikelihood.Plausible, true)]
    [InlineData(FindingLikelihood.Theoretical, true)]
    [InlineData(FindingLikelihood.Theoretical, false)]
    public async Task Likelihood_does_not_change_publication_voting_or_persisted_evidence(FindingLikelihood likelihood, bool anchored)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var finding = Finding(likelihood);
        if (!anchored) finding = finding with { Anchor = null };
        using var ctx = Context(source, finding);
        await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        if (anchored) Assert.Single(source.PostedFindings);
        else Assert.Empty(source.PostedFindings);
        Assert.Equal(anchored ? 1 : 2, source.GeneralComments.Count);
        Assert.DoesNotContain("Edge cases not posted", source.GeneralComments.Last());
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(source.Votes).Vote);
        Assert.Empty(source.StatusChanges);
        var row = Assert.Single(Assert.Single(store.Runs).Findings);
        Assert.True(row.Published);
        Assert.NotNull(row.ThreadId);
        Assert.Contains($"\"likelihood\":{(int)likelihood}", row.FindingJson);
    }

    [Fact]
    public async Task Theoretical_grade_does_not_protect_a_thread_from_normal_triage()
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new(7, "edge", ReviewThreadStatus.Active,
            [new(source.User.Id, "ReviewForge", true, "previous finding", DateTimeOffset.UtcNow.AddMinutes(-1)),
             new("human", "Author", false, "Is this reachable?", DateTimeOffset.UtcNow)]));
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical));
        ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with
        {
            Narrative = new() { ThreadActions = [new(7, ThreadActionKind.Resolve, "No longer reproduces")] },
        } };
        await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Single(source.Replies);
        Assert.Equal(ReviewThreadStatus.Fixed, Assert.Single(source.StatusChanges).Status);
    }

    [Fact]
    public async Task Theoretical_duplicates_remain_suppressed_without_a_second_summary_report()
    {
        var source = new FakePullRequestSource();
        var finding = Finding(FindingLikelihood.Theoretical);
        finding.Comparison = new("head-sha", FindingComparisonStatus.Duplicate, [7], "Already discussed", DateTimeOffset.UtcNow);
        using var ctx = Context(source, finding);
        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Empty(source.PostedFindings);
        var summary = Assert.Single(source.GeneralComments);
        Assert.Contains("Duplicates suppressed", summary);
        Assert.DoesNotContain("Unusual input", summary);
        Assert.DoesNotContain("caller.cs:4", summary);
    }
}

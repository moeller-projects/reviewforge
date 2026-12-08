using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class PlausibilityPublicationTests
{
    private static RichFinding Finding(FindingLikelihood likelihood, string key = "edge", string severity = "low", string rule = "general.other") => new()
    {
        RuleId = rule, Title = "Unusual input", Severity = severity, Category = "bug", Description = "Claim",
        Anchor = new("code.cs", 3, 3), DedupeKey = key, Likelihood = likelihood, Trigger = "caller.cs:4 with empty input",
    };

    private static ReviewContext Context(FakePullRequestSource source, params RichFinding[] findings) => new(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
    {
        Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User, Threads = source.Threads },
        Validation = new() { AcceptedFindings = findings },
        Reasoning = new() { Result = new() { Narrative = new(), Findings = findings, Uncertainties = [] } },
    };

    private static Task Publish(ReviewContext context, FakePullRequestSource source, PlausibilityOptions options) =>
        new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance, plausibility: options)
            .ExecuteAsync(context, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(TheoreticalMode.Summary, 0, true)]
    [InlineData(TheoreticalMode.Inline, 1, false)]
    [InlineData(TheoreticalMode.Drop, 0, false)]
    public async Task Theoretical_modes_are_nonblocking_and_retain_accepted_findings(TheoreticalMode mode, int posted, bool summary)
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical));
        await Publish(ctx, source, new() { Enabled = true, Route = true, TheoreticalMode = mode });
        Assert.Equal(posted, source.PostedFindings.Count);
        Assert.Equal(summary, Assert.Single(source.GeneralComments).Contains("Edge cases not posted"));
        Assert.Equal(mode == TheoreticalMode.Drop ? ReviewerVote.NoResponse : ReviewerVote.ApprovedWithSuggestions, Assert.Single(source.Votes).Vote);
        if (mode == TheoreticalMode.Drop) Assert.Equal(ReviewThreadStatus.Closed, Assert.Single(source.StatusChanges).Status);
        else Assert.Empty(source.StatusChanges);
        Assert.Single(ctx.Validation.AcceptedFindings);
        if (summary) Assert.Contains("caller.cs:4 with empty input", source.GeneralComments[0]);
        if (posted == 0) Assert.Empty(ctx.Published.PostedThreadIds);
    }

    [Theory]
    [InlineData(FindingLikelihood.Expected, false, ReviewerVote.WaitingForAuthor)]
    [InlineData(FindingLikelihood.Unknown, false, ReviewerVote.WaitingForAuthor)]
    [InlineData(FindingLikelihood.Plausible, false, ReviewerVote.ApprovedWithSuggestions)]
    [InlineData(FindingLikelihood.Plausible, true, ReviewerVote.WaitingForAuthor)]
    public async Task Inline_routing_preserves_unknowns_and_configures_plausible_blocking(FindingLikelihood likelihood, bool blocks, ReviewerVote vote)
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(likelihood));
        await Publish(ctx, source, new() { Enabled = true, Route = true, PlausibleBlocks = blocks });
        var body = Assert.Single(source.PostedFindingBodies);
        Assert.Equal(likelihood == FindingLikelihood.Plausible, body.Contains("**Edge case**"));
        if (likelihood == FindingLikelihood.Plausible) Assert.Contains("caller.cs:4 with empty input", body);
        Assert.StartsWith(CommentFormatter.BotPreamble, body);
        Assert.Equal(vote, Assert.Single(source.Votes).Vote);
        Assert.Empty(source.StatusChanges);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Routing_requires_both_flags_and_shadow_is_byte_identical(bool enabled, bool route)
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Plausible), Finding(FindingLikelihood.Theoretical, "other"));
        await Publish(ctx, source, new() { Enabled = enabled, Route = route });
        Assert.Equal(2, source.PostedFindings.Count);
        Assert.All(source.PostedFindingBodies, body => Assert.DoesNotContain("**Edge case**", body));
        Assert.DoesNotContain("Edge cases not posted", Assert.Single(source.GeneralComments));
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(source.Votes).Vote);
    }

    [Fact]
    public async Task Deterministic_findings_always_post_and_block_even_with_an_incorrect_grade()
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical, rule: "homoglyph/mixed-script-identifier"));
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        Assert.Single(source.PostedFindings);
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(source.Votes).Vote);
    }

    [Fact]
    public async Task Critical_theoretical_findings_stay_inline_but_do_not_block()
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical, severity: "critical"));
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        Assert.Single(source.PostedFindings);
        Assert.DoesNotContain("Edge cases not posted", Assert.Single(source.GeneralComments));
        Assert.Equal(ReviewerVote.ApprovedWithSuggestions, Assert.Single(source.Votes).Vote);
    }

    [Fact]
    public async Task Previously_posted_theoretical_thread_is_left_untouched()
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new(7, "edge", ReviewThreadStatus.Active,
            [new(source.User.Id, "ReviewForge", true, "previous finding", DateTimeOffset.UtcNow.AddMinutes(-1)),
             new("human", "Author", false, "Is this reachable?", DateTimeOffset.UtcNow)]));
        var finding = Finding(FindingLikelihood.Theoretical);
        finding.Comparison = new("head-sha", FindingComparisonStatus.Uncertain, [7], "Now theoretical", DateTimeOffset.UtcNow);
        using var ctx = Context(source, finding);
        ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with
        {
            Narrative = new() { ThreadActions = [new(7, ThreadActionKind.Resolve, "Only theoretical")] },
        } };
        await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance,
            new() { Enabled = true, Route = true }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Publish(ctx, source, new() { Enabled = true, Route = true, TheoreticalMode = TheoreticalMode.Inline });
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Equal(7, Assert.Single(ctx.Triage.UnansweredThreads));
    }

    [Theory]
    [InlineData(ReviewThreadStatus.Fixed, false)]
    [InlineData(ReviewThreadStatus.Closed, false)]
    [InlineData(ReviewThreadStatus.Fixed, true)]
    [InlineData(ReviewThreadStatus.Closed, true)]
    public async Task Theoretical_regressions_do_not_reopen_or_reply_to_resolved_threads(ReviewThreadStatus status, bool narrative)
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new(7, "edge", status,
            [new(source.User.Id, "ReviewForge", true, "previous finding", DateTimeOffset.UtcNow)]));
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical));
        ctx.Reasoning.Collector.MarkRegressed("edge");
        if (narrative)
            ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with
            {
                Narrative = new() { ThreadActions = [new(7, ThreadActionKind.Reopen, "Regression")] },
            } };
        await new TriageThreadsStage(source, NullLogger<TriageThreadsStage>.Instance,
            new() { Enabled = true, Route = true }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Equal(status, source.Threads[0].Status);
    }

    [Theory]
    [InlineData(TheoreticalMode.Summary)]
    [InlineData(TheoreticalMode.Drop)]
    public async Task Suppressed_findings_remain_accepted_and_unpublished_in_durable_history(TheoreticalMode mode)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        using var ctx = Context(source, Finding(FindingLikelihood.Theoretical));
        await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance,
            plausibility: new() { Enabled = true, Route = true, TheoreticalMode = mode }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var run = Assert.Single(store.Runs);
        var row = Assert.Single(run.Findings);
        Assert.False(row.Published);
        Assert.Null(row.ThreadId);
        Assert.Contains("\"likelihood\":3", row.FindingJson);
        Assert.Single(run.FindingObservations!);
        Assert.True(run.Success);
    }

    [Fact]
    public async Task Edge_case_text_cannot_escape_the_collapsed_list_or_inject_new_blocks()
    {
        var source = new FakePullRequestSource();
        var finding = Finding(FindingLikelihood.Theoretical) with
        {
            Title = "title </details><script>alert()</script>", Trigger = "caller\n</details>\r`input`",
        };
        using var ctx = Context(source, finding);
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        var summary = Assert.Single(source.GeneralComments);
        Assert.DoesNotContain("<script>", summary);
        Assert.Contains("&lt;/details&gt;", summary);
        Assert.Contains("&#96;input&#96;", summary);
        Assert.Equal(1, summary.Split("</details>", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task General_plausible_findings_include_the_label_and_custom_nonblocking_vote()
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Plausible) with { Anchor = null });
        await Publish(ctx, source, new() { Enabled = true, Route = true, NonBlockingVote = ReviewerVote.Approved });
        Assert.Empty(source.PostedFindings);
        Assert.Equal(2, source.GeneralComments.Count);
        Assert.Contains("**Edge case**", source.GeneralComments[0]);
        Assert.Equal(ReviewerVote.Approved, Assert.Single(source.Votes).Vote);
    }

    [Fact]
    public async Task Clean_routing_keeps_the_existing_vote_and_closes_summary()
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source);
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        Assert.Equal(ReviewerVote.NoResponse, Assert.Single(source.Votes).Vote);
        Assert.Equal(ReviewThreadStatus.Closed, Assert.Single(source.StatusChanges).Status);
    }

    [Fact]
    public async Task Blocking_findings_and_questions_override_nonblocking_vote()
    {
        var source = new FakePullRequestSource();
        using var ctx = Context(source, Finding(FindingLikelihood.Expected), Finding(FindingLikelihood.Theoretical, "other"));
        await Publish(ctx, source, new() { Enabled = true, Route = true, NonBlockingVote = ReviewerVote.Approved });
        Assert.Single(source.PostedFindings);
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(source.Votes).Vote);
        source.Votes.Clear();
        ctx.Validation = ctx.Validation with { AcceptedFindings = [Finding(FindingLikelihood.Theoretical)] };
        ctx.Triage = ctx.Triage with { UnansweredThreads = [9] };
        await Publish(ctx, source, new() { Enabled = true, Route = true });
        Assert.Equal(ReviewerVote.WaitingForAuthor, Assert.Single(source.Votes).Vote);
    }
}

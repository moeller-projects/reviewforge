using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public class AutoFixPublishTests
{
    private static readonly PrKey Key = new("o", "p", "r", 1);

    private static RichFinding Fixable(string dedupeKey = "k1")
        => new()
        {
            RuleId = "bash.unquoted-vars", Title = "Quote the variable", Severity = "medium",
            Category = "bug", Description = "The variable should be quoted.",
            Anchor = new FindingAnchor("script.sh", 5, 5), DedupeKey = dedupeKey,
            AppliedFix = new AppliedFix(
                dedupeKey,
                new FixProposal(
                    "script.sh", 3, 3,
                    "echo \"$name\"",
                    "Quoting prevents word-splitting on the value.")),
        };

    private static ReviewContext Ctx(FakePullRequestSource source)
        => new(Key, DateTimeOffset.UtcNow)
        {
            Fetch = new()
            {
                PullRequest = source.Pr,
                CurrentUser = source.User,
                Threads = source.Threads,
            },
            Reasoning = new()
            {
                Result = new ReviewResult {Narrative = new ReviewNarrative(), Findings = [], Uncertainties = []},
            },
        };

    [Fact]
    public async Task Fixed_finding_posts_new_thread_anchored_at_the_fix_range()
    {
        var source = new FakePullRequestSource();
        var ctx = Ctx(source);
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Fixable()]};

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, CancellationToken.None);

        var (finding, _) = Assert.Single(source.PostedFindings);
        Assert.Equal("script.sh", finding.Anchor!.FilePath);
        Assert.Equal(3, finding.Anchor.StartLine); // moved from the finding anchor (5,5) to the fix range
        Assert.Equal(3, finding.Anchor.EndLine);
        var body = Assert.Single(source.PostedFindingBodies);
        Assert.Contains("### 🔧 Should fix: Quote the variable\n", body);
        Assert.Contains("<small>`medium` / `bash.unquoted-vars` / `bug`</small>", body);
        Assert.Contains("**Fix available** — Quoting prevents word-splitting on the value.", body);
        Assert.Contains("```suggestion\necho \"$name\"\n```", body);
        // The finding keeps its fix attribution after publishing (persistence reads it).
        Assert.NotNull(finding.AppliedFix);
    }

    [Fact]
    public async Task Fixed_finding_with_live_thread_replies_with_the_fix_instead_of_suppressing()
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new ReviewThread(7, "k1", ReviewThreadStatus.Active,
            [new ThreadComment("b", "bot", true, "old finding", DateTimeOffset.UtcNow)]));
        var ctx = Ctx(source);
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Fixable()]};

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(source.PostedFindings); // Mechanism B would re-post; the fix must not duplicate
        var (threadId, text) = Assert.Single(source.Replies);
        Assert.Equal(7, threadId);
        Assert.Contains("### 🔧 Should fix: Quote the variable\n", text);
        Assert.EndsWith("<small>`medium` / `bash.unquoted-vars` / `bug`</small>\n", text);
        Assert.Contains("```suggestion", text);
    }

    [Theory]
    [InlineData(ReviewThreadStatus.WontFix)]
    [InlineData(ReviewThreadStatus.ByDesign)]
    public async Task Legacy_suggestion_reply_targets_the_live_thread_not_an_earlier_decision_with_the_same_key(ReviewThreadStatus decision)
    {
        var source = new FakePullRequestSource();
        var root = new ThreadComment("b", "bot", true, "old finding", DateTimeOffset.UtcNow);
        source.Threads.Add(new ReviewThread(7, "k1", decision, [root]));
        source.Threads.Add(new ReviewThread(8, "k1", ReviewThreadStatus.Active, [root]));
        using var ctx = Ctx(source);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [Fixable()] };

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(8, Assert.Single(source.Replies).ThreadId);
        Assert.Empty(source.PostedFindings);
        Assert.DoesNotContain(source.StatusChanges, change => change.ThreadId == 7);
    }

    [Fact]
    public async Task Compared_non_duplicate_suggestion_uses_a_fresh_fix_range_instead_of_the_old_thread_anchor()
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new ReviewThread(7, "k1", ReviewThreadStatus.Active,
            [new ThreadComment(source.User.Id, "ReviewForge", true, "old finding", DateTimeOffset.UtcNow)],
            new ThreadAnchor("script.sh", 5, 5)));
        var ctx = Ctx(source);
        var finding = Fixable();
        finding.Comparison = new("head-sha", FindingComparisonStatus.NoMatch, [], "New impact", DateTimeOffset.UtcNow);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Empty(source.Replies);
        var posted = Assert.Single(source.PostedFindings).Finding;
        Assert.Equal(3, posted.Anchor!.StartLine);
        Assert.Equal(3, posted.Anchor.EndLine);
        Assert.Contains("```suggestion", Assert.Single(source.PostedFindingBodies));
    }

    [Fact]
    public async Task Live_fix_reply_skips_exact_duplicate_on_retry()
    {
        var source = new FakePullRequestSource();
        var oldComment = new ThreadComment("b", "bot", true, "old finding", DateTimeOffset.UtcNow);
        source.Threads.Add(new ReviewThread(7, "k1", ReviewThreadStatus.Active, [oldComment]));
        var ctx = Ctx(source);
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Fixable()]};
        var stage = new PublishFindingsStage(
            source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance);

        await stage.ExecuteAsync(ctx, CancellationToken.None);
        var reply = Assert.Single(source.Replies).Text;

        source.Threads[0] = source.Threads[0] with
        {
            Comments = [oldComment, new ThreadComment("b", "bot", true, reply, DateTimeOffset.UtcNow)],
        };
        source.Replies.Clear();

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(source.Replies);
    }

    [Fact]
    public async Task Publish_rechecks_head_before_sequential_auto_fix_writes()
    {
        var source = new HeadChangingPullRequestSource();
        source.Threads.Add(new ReviewThread(7, "k1", ReviewThreadStatus.Active,
            [new ThreadComment("b", "bot", true, "old finding", DateTimeOffset.UtcNow)]));
        var ctx = Ctx(source);
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Fixable()]};

        await Assert.ThrowsAsync<PrHeadChangedException>(() =>
            new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
                .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Empty(source.Replies);
    }

    [Fact]
    public async Task Summary_counts_auto_fixes()
    {
        var source = new FakePullRequestSource();
        var ctx = Ctx(source);
        var finding = Fixable();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [finding]};
        ctx.AutoFix = ctx.AutoFix with {AppliedFixes = [finding.AppliedFix!]};

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, CancellationToken.None);

        var summary = Assert.Single(source.GeneralComments);
        Assert.Contains("> **Auto-fixes:** 1 suggestion(s) posted — review and apply individually.", summary);
    }

    [Fact]
    public async Task Summary_excludes_regressed_fixed_finding_suppressed_by_triage()
    {
        var source = new FakePullRequestSource();
        source.Threads.Add(new ReviewThread(7, "k1", ReviewThreadStatus.Fixed,
            [new ThreadComment("b", "bot", true, "old finding", DateTimeOffset.UtcNow)]));
        var finding = Fixable();
        finding.IsRegression = true;
        var ctx = Ctx(source);
        ctx.Reasoning.Collector.MarkRegressed("k1");
        ctx.Validation = ctx.Validation with {AcceptedFindings = [finding]};
        ctx.AutoFix = ctx.AutoFix with {AppliedFixes = [finding.AppliedFix!]};

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, CancellationToken.None);

        var summary = Assert.Single(source.GeneralComments);
        Assert.DoesNotContain("Auto-fixes", summary);
    }

    [Fact]
    public async Task No_fixes_no_summary_line()
    {
        var source = new FakePullRequestSource();
        var ctx = Ctx(source);

        await new PublishFindingsStage(source, new FakeFindingStore(), NullLogger<PublishFindingsStage>.Instance)
            .ExecuteAsync(ctx, CancellationToken.None);

        var summary = Assert.Single(source.GeneralComments);
        Assert.DoesNotContain("Auto-fixes", summary);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FormatFixedFinding_renders_suggestion_block_with_verbatim_replacement(bool includeProse)
    {
        var finding = Fixable();
        var text = CommentFormatter.FormatFinding(finding, includeSuggestedFix: includeProse);

        Assert.StartsWith(CommentFormatter.BotPreamble, text);
        Assert.Contains("### 🔧 Should fix: Quote the variable\n", text);
        Assert.Contains("```suggestion\necho \"$name\"\n```\n\n", text);
        Assert.EndsWith("<small>`medium` / `bash.unquoted-vars` / `bug`</small>\n", text);
    }

    [Fact]
    public void FormatFixedFinding_uses_longer_fence_for_backticks_in_replacement()
    {
        const string replacement = "line ``` inside";
        var finding = Fixable();
        finding.AppliedFix = new AppliedFix(
            "k1",
            new FixProposal("script.sh", 3, 3, replacement, "r"));

        var deterministic = CommentFormatter.FormatFinding(finding);
        Assert.Contains("````suggestion\nline ``` inside\n````", deterministic);

    }

    private sealed class HeadChangingPullRequestSource : FakePullRequestSource
    {
        private int _Fetches;

        public override Task<PullRequest> GetPullRequestAsync(PrKey pr, CancellationToken ct)
        {
            var fetch = Interlocked.Increment(ref _Fetches);
            return Task.FromResult(fetch == 1 ? Pr : Pr with {SourceCommitSha = "changed-head"});
        }
    }
}
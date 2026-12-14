using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Templates;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class CommentTemplateBranchTests
{
    [Theory]
    [InlineData("critical", "😱", "Must fix")]
    [InlineData("high", "😨", "Must fix")]
    [InlineData("medium", "😟", "Should fix")]
    [InlineData("low", "🤔", "Nice to have")]
    [InlineData("info", "😌", "Nice to have")]
    [InlineData("CrItIcAl", "😱", "Must fix")]
    [InlineData("HiGh", "😨", "Must fix")]
    [InlineData("MeDiUm", "😟", "Should fix")]
    [InlineData("LoW", "🤔", "Nice to have")]
    [InlineData("InFo", "😌", "Nice to have")]
    public void Finding_paths_use_case_insensitive_action_labels_and_metadata_footers(
        string severity, string icon, string action)
    {
        var finding = new RichFinding
        {
            RuleId = "rule", Title = "title", Severity = severity, Category = "bug", Description = "description",
            PublicationMarker = "<!--reviewforge:test-->",
        };
        var ordinary = CommentFormatter.FormatFinding(finding);
        finding.AppliedFix = new AppliedFix("key", new FixProposal("src/A.cs", 1, 1, "replacement", "rationale"));
        var deterministic = CommentFormatter.FormatFinding(finding);

        Assert.Contains($"\n\n### {icon} {action}: title\n\ndescription", ordinary);
        Assert.Contains($"\n\n### 🔧 {action}: title\n\ndescription", deterministic);
        foreach (var body in new[] { ordinary, deterministic })
        {
            Assert.StartsWith(CommentFormatter.BotPreamble, body);
            Assert.Contains($"\n\n<small>`{severity}` / `rule` / `bug`</small>\n", body);
            Assert.EndsWith("\n\n<!--reviewforge:test-->", body);
        }
        Assert.Contains("**Fix available** — rationale\n\n```suggestion\nreplacement\n```\n\n<small>", deterministic);
    }

    [Theory]
    [InlineData("Fixed", "abcdef1", "fix: update", "applied", null, null, "Fixed in abcdef1 — fix: update. applied")]
    [InlineData("Fixed", "abcdef1", null, null, null, null, "Fixed in abcdef1 — applied the requested correction. ")]
    [InlineData("Fixed", "abcdef1", "", " detail\n", null, null, "Fixed in abcdef1 — .  detail\n")]
    [InlineData("Fixed", null, null, "not published", null, null, "I can't safely act on this one: not published — needs a human decision.")]
    [InlineData("AgentDeclined", null, null, "ambiguous request", null, null, "I looked into this — ambiguous request. No change made.")]
    [InlineData("AgentDeclined", null, null, null, null, null, "I looked into this — I could not identify a safe change. No change made.")]
    [InlineData("AgentDeclined", null, null, "", null, null, "I looked into this — . No change made.")]
    [InlineData("NonIssue", null, null, null, "guard exists", null, "I don't think this is an issue: guard exists. Happy to revisit if I'm missing context.")]
    [InlineData("NonIssue", null, null, null, null, null, "I don't think this is an issue: the current code does not reproduce the concern. Happy to revisit if I'm missing context.")]
    [InlineData("NonIssue", null, null, null, "", null, "I don't think this is an issue: . Happy to revisit if I'm missing context.")]
    [InlineData("Question", null, null, null, "evidence", " answer\n", " answer\n")]
    [InlineData("Question", null, null, null, "evidence", null, "evidence")]
    [InlineData("Question", null, null, null, null, null, "I need more context to answer this question.")]
    [InlineData("Question", null, null, null, "evidence", "", "")]
    [InlineData("Question", null, null, null, "", null, "")]
    [InlineData("AlreadyFixed", null, null, null, "behavior exists", null, "This already holds on 1234567: behavior exists.")]
    [InlineData("AlreadyFixed", null, null, null, null, null, "This already holds on 1234567: the current head contains the requested behavior.")]
    [InlineData("AlreadyFixed", null, null, null, "", null, "This already holds on 1234567: .")]
    [InlineData("PushFailed", null, null, null, null, null, "The resolution could not be published; no change from this fix was published.")]
    [InlineData("Deferred", null, null, null, null, null, "This run's budget is exhausted; re-queued for the next resolve run.")]
    [InlineData("OutOfScope", null, null, "detail", "evidence", null, "I can't safely act on this one: detail — needs a human decision.")]
    [InlineData("OutOfScope", null, null, null, "evidence", null, "I can't safely act on this one: evidence — needs a human decision.")]
    [InlineData("OutOfScope", null, null, "", "evidence", null, "I can't safely act on this one:  — needs a human decision.")]
    [InlineData("VerifyFailed", null, null, "verification failed", null, null, "I can't safely act on this one: verification failed — needs a human decision.")]
    [InlineData("unknown", null, null, null, null, null, "I can't safely act on this one: needs a human decision — needs a human decision.")]
    public void Resolve_outcomes_preserve_exact_text_including_fallbacks_and_value_whitespace(
        string outcome, string? shortSha, string? subject, string? detail, string? evidence, string? answer, string expected)
        => Assert.Equal(expected, ScribanTextTemplateRenderer.Default.Render("Comments/resolve-outcome", new
        {
            Outcome = outcome,
            ShortSha = shortSha,
            Subject = subject,
            Detail = detail,
            Evidence = evidence,
            Answer = answer,
            HeadSha = "1234567",
        }));

    [Theory]
    [InlineData("verification-timeout", "Verification timed out after 30 seconds. log\n")]
    [InlineData("verification-failed", "Verification exited with code -1. log\n")]
    [InlineData("missing-branch", "The fix could not be committed because this pull request has no source branch reference.")]
    [InlineData("publish-failed", "the resolution was not published because local commit creation or branch push failed")]
    [InlineData("no-rationale", "apply the requested correction")]
    [InlineData("incomplete", "the fix pass did not complete task_done")]
    [InlineData("unauthorized", "commenter is not authorized to request edits")]
    [InlineData("missing-anchor", "comment has no safe file anchor")]
    [InlineData("outside-diff", "anchored file is not in the pull-request changed-file manifest")]
    [InlineData("denied-path", "anchored file is denied by the checkout path policy")]
    [InlineData("unknown", "")]
    public void Resolve_details_preserve_exact_text(string status, string expected)
        => Assert.Equal(expected, ScribanTextTemplateRenderer.Default.Render("Comments/resolve-detail", new
        {
            Status = status,
            Seconds = "30",
            ExitCode = -1,
            Output = "log\n",
        }));

}

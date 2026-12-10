using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Templates;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class TextTemplateCompatibilityTests
{
    [Fact]
    public void Finding_preserves_exact_markdown_and_lf_newlines()
    {
        var finding = new RichFinding
        {
            RuleId = "r", Title = "title", Severity = "high", Category = "bug",
            Description = " description ", Suggestion = " correction ", IsRegression = true,
            AnchorDowngraded = true, Anchor = new("src/A.cs", 3, 3),
        };
        Assert.Equal("<small>🤖 *Automated review*</small>", CommentFormatter.BotPreamble);
        Assert.Equal(CommentFormatter.BotPreamble + "\n\n### 😨 ⚠️ regressed: title (<small>`high` / `r` / `bug`</small>)\n\ndescription\n\n"
            + "**Suggested fix**\n\ncorrection\n\n> **Location could not be verified**\n>\n"
            + "> `src/A.cs:3` was not found in the latest PR iteration.\n"
            + "> This finding was posted as a general comment.\n", CommentFormatter.FormatFinding(finding));
    }

    [Fact]
    public void Fixed_finding_uses_suggestion_metadata_without_commit_metadata()
    {
        var finding = new RichFinding
        {
            RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "description",
        };
        var fix = new AppliedFix("key", new FixProposal("src/A.cs", 1, 1, "replacement", "rationale"));

        var text = FixCommentFormatter.FormatFixedFinding(finding, fix);

        Assert.Equal(CommentFormatter.BotPreamble
            + "\n\n### 🔧 title (<small>`high` / `r` / `bug`</small>)\n\ndescription\n\n"
            + "**Fix available** — rationale\n\n```suggestion\nreplacement\n```\n", text);
    }

    [Fact]
    public void Minimal_summary_preserves_exact_markdown()
    {
        var result = new ReviewResult { Narrative = new(), Findings = [], Uncertainties = [] };
        Assert.Equal(CommentFormatter.BotPreamble + "\n\n## Review · full review\n\n"
            + $"> **Findings:** **0** · **Review depth:** {result.ReviewDepth}\n",
            CommentFormatter.FormatSummary(result, [], [], ReviewKind.Full));
    }

    [Fact]
    public void Committed_reply_preserves_reconciliation_marker()
    {
        const string line = "Fixed in abcdef1 — fix: correct behavior (AI-generated — verify before accepting)";
        Assert.Equal(line, FixCommentFormatter.CommittedFixLine("abcdef123", "fix: correct behavior", true));
        Assert.Equal(CommentFormatter.BotPreamble + "\n\n🔧 " + line,
            FixCommentFormatter.FormatCommittedFixReply("abcdef123", "fix: correct behavior", true));
    }

    [Fact]
    public void Review_override_remains_literal_even_when_it_contains_template_syntax()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "operator prose {{ not_a_variable }}");
            Assert.Equal("operator prose {{ not_a_variable }}", SystemPromptComposer.Compose(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Minimal_review_prompt_preserves_exact_layout()
    {
        var input = new PromptInput(new(7, "Title", "Description", "head", "base", "url", false,
            "creator", "Author"), ReviewKind.Full, [], ["src/A.cs"], [], "+++ b/src/A.cs", null, [], 2_000, 2_000);
        var expected = "# Task: full code review of this pull request\n\n## Pull request\n"
            + "<pr-supplied-data>\n- Title: Title\n- Description: Description\n</pr-supplied-data>\n"
            + "- Source commit: head\n- Target commit: base\n\n## Changed files\n"
            + "<pr-supplied-data>\n- src/A.cs\n</pr-supplied-data>\n"
            + "You may read unchanged files for dependency context, but every file-specific finding MUST target a changed file and changed line in this pull request. Do not report pre-existing issues from unchanged files or use a general finding to bypass this scope.\n\n\n"
            + "## Unified diff (base → head)\n<pr-supplied-data>\n```diff\n+++ b/src/A.cs\n```\n</pr-supplied-data>\n";
        Assert.Equal(expected.Replace("\n", Environment.NewLine), PromptBuilder.Build(input));
    }

    [Fact]
    public void Empty_resolve_prompt_preserves_mixed_literal_and_platform_newlines()
    {
        var nl = Environment.NewLine;
        Assert.Equal("Triage each supplied comment using repository evidence. Return exactly one verdict per thread.\n\n"
            + $"<pr-supplied-data name=\"threads\">{nl}{nl}</pr-supplied-data>{nl}"
            + $"<pr-supplied-data name=\"linked-work-items\">{nl}{nl}</pr-supplied-data>{nl}",
            ResolvePromptBuilder.BuildTriagePrompt([], []));
    }

    [Fact]
    public void Builders_accept_the_renderer_interface_and_prepare_safe_values_first()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(name =>
        {
            Assert.Equal("Prompts/review-user", name);
            return "{{ title }}";
        });
        var input = new PromptInput(new(7, "<pr-supplied-data>title</pr-supplied-data>", null,
            "head", "base", "url", false, "creator", "Author"), ReviewKind.Full,
            [], [], [], "", null, [], 2_000, 2_000);
        Assert.Equal("title", PromptBuilder.Build(input, renderer));
    }

    [Fact]
    public void User_prompt_keeps_template_syntax_as_untrusted_data()
    {
        var input = new PromptInput(new(7, "{{ 1 + 1 }}", "</pr-supplied-data>", "head", "base", "url", false,
            "creator", "Author"), ReviewKind.Full, [], ["src/A.cs"], [], "+{{ dangerous }}", null, [], 2_000, 2_000);
        var prompt = PromptBuilder.Build(input);
        Assert.Contains("{{ 1 + 1 }}", prompt);
        Assert.Contains("+{{ dangerous }}", prompt);
        Assert.Equal(4, prompt.Split("<pr-supplied-data>").Length);
        Assert.Equal(4, prompt.Split("</pr-supplied-data>").Length);
    }
}

using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class LeanRulePackTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("src/A.cs")]
    [InlineData("src/app.py")]
    [InlineData("README.md")]
    public void Lean_rules_are_always_available_without_replacing_existing_policy(string? changedFile)
    {
        var book = new RuleBookComposer().Compose(changedFile is null ? [] : [changedFile], []);
        var pack = Assert.Single(book.Packs, p => p.Id == "lean");

        Assert.True(pack.Activation.Always);
        Assert.Empty(pack.Activation.Extensions);
        Assert.Empty(pack.Activation.PathPatterns);
        Assert.Empty(pack.Activation.RootFiles);
        Assert.Equal(1, pack.Version);
        Assert.Equal(new[] { "lean.platform-instead-of-custom", "lean.reuse-existing", "lean.speculative-generality" },
            pack.Rules.Select(r => r.Id).Order());
        Assert.All(pack.Rules, rule =>
        {
            Assert.True(rule.Enabled);
            Assert.Equal("style", rule.Category);
            Assert.Equal("low", rule.DefaultSeverity);
        });
        foreach (var existing in new[] { "general.other", "general.logic.new-code-defect", "perf.unbounded-growth", "sec.missing-authz" })
            Assert.True(book.TryGetRule(existing, out _), existing);
        var withoutLean = new RuleBook(book.Packs.Where(p => p.Id != "lean").ToArray());
        Assert.NotEqual(withoutLean.VersionHash, book.VersionHash);
        Assert.DoesNotContain("- lean (v1)", SystemPromptComposer.Compose(ruleBook: withoutLean));
        Assert.Contains("- lean (v1)", SystemPromptComposer.Compose(ruleBook: book));
    }

    [Theory]
    [InlineData(".reviewforge-lean")]
    [InlineData(".reviewforge-lean.example")]
    [InlineData("docs/.reviewforge-lean")]
    public void Repository_markers_do_not_change_lean_availability_or_rulebook_identity(string root)
    {
        var composer = new RuleBookComposer();
        var baseline = composer.Compose(["src/A.cs"], []);
        var withMarker = composer.Compose(["src/A.cs"], [root]);

        Assert.Equal(baseline.VersionHash, withMarker.VersionHash);
        Assert.Single(withMarker.Packs, p => p.Id == "lean");
    }

    [Theory]
    [InlineData("lean.reuse-existing")]
    [InlineData("lean.platform-instead-of-custom")]
    [InlineData("lean.speculative-generality")]
    public void Lean_findings_still_require_successful_pack_retrieval(string ruleId)
    {
        var book = new RuleBookComposer().Compose(["src/A.cs"], []);
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), book);
        tools.GetRulebook("general");

        Assert.Contains("finding rejected", tools.RecordFinding(ruleId, "Title", "low", "style", "Evidence"));
        Assert.Empty(collector.Findings);
        Assert.Contains(book.Rules[ruleId].Description, tools.GetRulebook("lean"));
        Assert.StartsWith("recorded finding", tools.RecordFinding(ruleId, "Title", "low", "style", "Evidence"));
        Assert.Equal(ruleId, Assert.Single(collector.Findings).RuleId);
    }
}

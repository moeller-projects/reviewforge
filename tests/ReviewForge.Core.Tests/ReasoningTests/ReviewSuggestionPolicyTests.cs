using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class ReviewSuggestionPolicyTests
{
    [Theory]
    [InlineData("smallest safe change")]
    [InlineData("Prefer existing mechanisms")]
    [InlineData("optional hardening")]
    [InlineData("security or required data-integrity guarantees")]
    [InlineData("supported workloads, documented limits, measurements, or a concrete resource-exhaustion scenario")]
    public void Embedded_review_prompt_requires_proportional_evidence_backed_suggestions(string policy)
        => Assert.Contains(policy, SystemPromptComposer.Compose());

    [Fact]
    public void Unbounded_growth_rule_requires_workload_evidence_and_does_not_invent_export_limits()
    {
        var book = new RuleBookComposer().Compose(["a.cs"], []);
        var rule = book.Rules["perf.unbounded-growth"];

        Assert.Contains("supported workloads", rule.Description);
        Assert.Contains("complete snapshot", rule.Description);
        Assert.Contains("business limits", rule.Description);
        Assert.True(Assert.Single(book.Packs, p => p.Id == "performance").Version > 1);
    }

    [Fact]
    public void Verifier_requires_independent_evidence_for_the_issue_and_its_suggestion()
    {
        var policy = FindingsVerifierPrompt.System;

        Assert.Contains("suggestionVerdict", policy);
        Assert.Contains("independently", policy);
        Assert.Contains("smallest safe change", policy);
        Assert.Contains("supported workloads", policy);
        Assert.Contains("security or required data-integrity guarantees", policy);
        Assert.DoesNotContain("When unsure, confirm", policy);
    }
}

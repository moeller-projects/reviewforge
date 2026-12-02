using System.Reflection;
using System.Text.Json;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class ReviewPolicyEvaluationFixtureTests
{
    [Fact]
    public void Every_audited_rule_has_a_distinct_benign_harmful_pair_and_qualifier()
    {
        using var resource = typeof(ReviewPolicyEvaluationFixtureTests).Assembly
            .GetManifestResourceStream("ReviewForge.Core.Tests.ReviewPolicyCounterexamples.json")!;
        using var document = JsonDocument.Parse(resource);
        var examples = document.RootElement.EnumerateArray().ToArray();
        // Align the corpus with the independently declared audited-rule regression list.
        var expected = typeof(RulePolicyRegressionTests)
            .GetMethod(nameof(RulePolicyRegressionTests.Full_rule_descriptions_include_the_audited_counterexample))!
            .CustomAttributes.Where(a => a.AttributeType == typeof(InlineDataAttribute))
            .Select(a => ((IEnumerable<CustomAttributeTypedArgument>)a.ConstructorArguments[0].Value!).First().Value as string)
            .Order().ToArray();
        Assert.Equal(expected, examples.Select(c => c.GetProperty("ruleId").GetString()).Order());
        Assert.All(examples, example =>
        {
            Assert.False(string.IsNullOrWhiteSpace(example.GetProperty("qualifier").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(example.GetProperty("benign").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(example.GetProperty("harmful").GetString()));
            Assert.NotEqual(example.GetProperty("benign").GetString(), example.GetProperty("harmful").GetString());
        });
    }

    [Fact]
    public void Synthetic_counterexample_pairs_cover_every_active_pack_and_reference_real_rules()
    {
        using var resource = typeof(ReviewPolicyEvaluationFixtureTests).Assembly
            .GetManifestResourceStream("ReviewForge.Core.Tests.ReviewPolicyCases.json")!;
        using var document = JsonDocument.Parse(resource);
        var cases = document.RootElement.EnumerateArray().ToArray();
        var book = new RuleBookComposer().Compose(
            ["a.cs", "app.component.ts", "a.py", "a.sql", "a.sh", "a.ps1", "a.css", "Dockerfile", "package.json",
             "mongodb/query.js", ".github/workflows/test.yml"], ["angular.json"]);

        Assert.Equal(cases.Length, cases.Select(c => c.GetProperty("id").GetString()).Distinct().Count());
        Assert.Equal(book.Packs.Select(p => p.Id).Order(), cases.Select(c => c.GetProperty("pack").GetString()).Distinct().Order());
        Assert.All(cases, testCase =>
        {
            var pack = Assert.Single(book.Packs, p => p.Id == testCase.GetProperty("pack").GetString());
            Assert.Contains(pack.Rules, r => r.Id == testCase.GetProperty("ruleId").GetString());
            foreach (var field in new[] { "id", "benignCode", "benignContext", "harmfulCode", "harmfulContext" })
                Assert.False(string.IsNullOrWhiteSpace(testCase.GetProperty(field).GetString()));
            Assert.NotEqual(testCase.GetProperty("benignCode").GetString(), testCase.GetProperty("harmfulCode").GetString());
            Assert.NotEmpty(testCase.GetProperty("sources").EnumerateArray());
            Assert.All(testCase.GetProperty("sources").EnumerateArray(), source =>
                Assert.StartsWith("https://", source.GetString()));
        });
    }
}

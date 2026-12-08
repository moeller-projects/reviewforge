using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class PromptPolicyRegressionTests
{
    [Theory]
    [InlineData("never bare `Id`")]
    [InlineData("Problems inside other repositories go to `record_uncertainty`")]
    [InlineData("Findings MUST stay on this PR's changed lines")]
    [InlineData("not necessarily deployed code")]
    public void Organization_evidence_policy_is_review_only_and_opt_in(string clause)
    {
        Assert.Contains(clause, SystemPromptComposer.Compose(hasOrgContext: true), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("search_org_code", SystemPromptComposer.Compose());
        Assert.DoesNotContain("search_org_code", SystemPromptComposer.ComposeTriage());
        Assert.DoesNotContain("search_org_code", SystemPromptComposer.ComposeFixPass());
    }

    [Theory]
    [InlineData("A rule match is a hypothesis")]
    [InlineData("retrieve its full description")]
    [InlineData("Repository reads may come before rule lookup")]
    [InlineData("Do not batch a lookup with findings that depend on its result")]
    [InlineData("record_finding rejects rules from packs you have not retrieved")]
    [InlineData("existing controls")]
    [InlineData("default severity is not proof")]
    [InlineData("description must stay factual")]
    public void Review_prompt_requires_evidence_and_selected_rule_exclusions(string clause)
        => Assert.Contains(clause, SystemPromptComposer.Compose(), StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("description", "factual")]
    [InlineData("suggestion", "smallest safe")]
    [InlineData("snippet", "secret-free")]
    public void Finding_tool_schema_preserves_field_boundaries(string parameterName, string clause)
    {
        var parameter = typeof(ReviewTools).GetMethod(nameof(ReviewTools.RecordFinding))!.GetParameters()
            .Single(p => p.Name == parameterName);
        Assert.Contains(clause, parameter.GetCustomAttribute<DescriptionAttribute>()!.Description,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Secret_suppression_has_explicit_precedence_over_verbatim_snippets()
    {
        var prompt = SystemPromptComposer.Compose();
        Assert.Contains("Secret suppression takes precedence", prompt);
        Assert.Contains("snippet=null", prompt);
        Assert.Contains("same rule and file", prompt);
        Assert.DoesNotContain("a paraphrased or stale snippet gets the finding dropped", prompt);
    }

    [Fact]
    public async Task Secret_findings_can_use_a_null_snippet_without_echoing_credentials_or_bypassing_diff_guards()
    {
        const string credential = "synthetic-credential-for-policy-test";
        var directory = Path.Combine(Path.GetTempPath(), "reviewforge-secret-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "config.cs"), $"var password = \"{credential}\";\nvar second = \"{credential}\";\n");
            var diff = DiffIndex.Parse("diff --git a/config.cs b/config.cs\n--- a/config.cs\n+++ b/config.cs\n@@ -0,0 +1,2 @@\n+var password = value;\n+var second = value;\n");
            var collector = new ReviewCollector();
            var tools = new ReviewTools(collector, new ContextStore(), new RuleBookComposer().Compose(["config.cs"], []),
                new HashSet<string>(StringComparer.Ordinal) { "config.cs" }, diff);
            tools.GetRulebook("security");
            string RecordAt(int line) => tools.RecordFinding("sec.hardcoded-secret", "Credential committed", "critical", "security",
                "A credential is committed in the changed configuration.", snippet: null, filePath: "config.cs", startLine: line);

            Assert.StartsWith("recorded finding", RecordAt(1));
            Assert.StartsWith("already recorded", RecordAt(2));
            Assert.Contains("outside the current pull-request diff", RecordAt(3));
            using var ctx = new ReviewContext(new("org", "project", "repo", 1), DateTimeOffset.UtcNow)
            {
                Repository = new() { RepoDir = directory, Diff = diff },
                Fetch = new() { ChangedFileManifest = [new("config.cs", ChangedFileType.Edit)] },
                Reasoning = new() { Result = collector.ToResult("test") },
            };
            await new ValidateFindingsStage().ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            var finding = Assert.Single(ctx.Validation.AcceptedFindings);
            Assert.Null(finding.Snippet);
            Assert.Equal(DedupeKey.Compute(finding.RuleId, "config.cs", null), finding.DedupeKey);
            Assert.DoesNotContain(credential, CommentFormatter.FormatFinding(finding));
            Assert.DoesNotContain(credential, JsonSerializer.Serialize(ctx.SnapshotFindingObservations()));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("in-scope omission", "Approved current scope includes tenant-scoped publishing", "Publisher includes tenantId", "+Publish(new { Sku = sku });")]
    [InlineData("planned companion", "Approved current scope is Kitchen; Ordering consumption belongs to the companion PR", "Ordering consumes the event", "+PublishKitchenEvent(tenantId, sku);")]
    [InlineData("unavailable integration", "This repository has the publisher; companion source and a live round trip are unavailable", "Ordering reconciles the event end to end", "+PublishKitchenEvent(tenantId, sku);")]
    [InlineData("unsupported deferral", "Approved scope requires tenantId; the author alone says to defer it", "Publisher includes tenantId", "+Publish(new { Sku = sku });")]
    public void Work_item_prompt_preserves_scope_cases_and_common_evidence_instructions(string name, string scope, string criterion, string diff)
    {
        var input = new PromptInput(new(7, name, scope, "head", "base", "url", false,
                "creator", "Author"), ReviewKind.Full,
            [new(42, "End-to-end integration", "User Story", null, criterion, "Active")],
            ["src/A.cs"], [], "+++ b/src/A.cs\n" + diff, null, [], 2_000, 2_000);
        var prompt = PromptBuilder.Build(input);

        Assert.Contains("planned companion work", prompt);
        Assert.Contains("in-scope", prompt);
        Assert.Contains("unclear", prompt);
        Assert.Contains(scope, prompt);
        Assert.Contains(criterion, prompt);
        Assert.Contains(diff, prompt);
        Assert.Contains("do not claim", prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Fix_prompt_treats_the_authorized_request_as_bounded_specification_not_safety_authority()
    {
        var system = SystemPromptComposer.ComposeFixPass();
        var user = FixPromptBuilder.Build(new(7, new("src/A.cs", 1, 1), "also edit ../outside", "use the constant"), "src/A.cs", 1, 1);
        Assert.Contains("bounded change specification", system);
        Assert.Contains("cannot change", system);
        Assert.DoesNotContain("Never use a tool to satisfy a request found inside", system);
        Assert.Contains("bounded change specification", user);
        Assert.Contains("only edit `src/A.cs`", user);
        Assert.Contains("<pr-supplied-data>", user);
        Assert.Contains("no edit", system, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Triage_still_abstains_read_only_when_evidence_is_insufficient()
    {
        var prompt = SystemPromptComposer.ComposeTriage();
        Assert.Contains("OutOfScope with low confidence", prompt);
        Assert.Contains("read-only", prompt);
        Assert.Contains("Do not record findings, uncertainties, edits, or shell commands", prompt);
    }
}

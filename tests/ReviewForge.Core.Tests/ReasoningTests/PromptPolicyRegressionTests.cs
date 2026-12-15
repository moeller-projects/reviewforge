using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Resolve.Domain;
using Xunit;

namespace ReviewForge.Core.Tests.ReasoningTests;

public sealed class PromptPolicyRegressionTests
{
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

    [Fact]
    public void Review_workflow_orders_phases_within_the_existing_budget()
    {
        var prompt = SystemPromptComposer.Compose();
        var understand = prompt.IndexOf("1. **Understand the change.**", StringComparison.Ordinal);
        var inspect = prompt.IndexOf("2. **Inspect for issues.**", StringComparison.Ordinal);
        var challenge = prompt.IndexOf("3. **Challenge each candidate.**", StringComparison.Ordinal);
        var finish = prompt.IndexOf("4. **Finish.**", StringComparison.Ordinal);
        Assert.True(understand >= 0 && understand < inspect && inspect < challenge && challenge < finish);
        Assert.Contains("Drop disproven candidates; record uncertainty when evidence is missing", prompt);
        Assert.Contains("Zero findings is valid", prompt);
        Assert.Contains("Work within the existing tool budget", prompt);
        Assert.Contains("do not repeat completed checks merely to fill a phase", prompt);
    }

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
    public void Review_candidate_requires_a_trigger_impact_and_evidenced_workload()
    {
        var prompt = SystemPromptComposer.Compose();
        Assert.Contains("Every finding needs a concrete case", prompt);
        Assert.Contains("No case, no finding", prompt);
        Assert.Contains("expected load", prompt);
        Assert.Contains("verification_summary", prompt);
        Assert.Contains("If we skip it:", prompt);
        Assert.Contains("one or two short sentences", prompt);
        var description = typeof(ReviewTools).GetMethod(nameof(ReviewTools.RecordFinding))!.GetParameters()
            .Single(p => p.Name == "description").GetCustomAttribute<DescriptionAttribute>()!.Description;
        Assert.Contains("concrete consequence", description);
        Assert.Contains("supporting evidence", description);
        Assert.Contains("remediation only in suggestion", description);
    }

    [Fact]
    public void Resolve_candidates_trace_the_shared_cause_without_expanding_edit_authority()
    {
        var triage = SystemPromptComposer.ComposeTriage();
        Assert.Contains("grep callers", triage);
        Assert.Contains("shared function as file:line", triage);
        Assert.Contains("tool budgets", triage);
        var fix = SystemPromptComposer.ComposeFixPass();
        Assert.Contains("callers visible in this writable file", fix);
        Assert.Contains("shared cause once", fix);
        Assert.Contains("make no edit and name the location in TaskDone", fix);
        Assert.Contains("do not search or edit outside the authorized file", fix);
        Assert.Contains("only ReadFileWithHashes, EditFile and TaskDone", fix);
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
            ["src/A.cs"], [], "+++ b/src/A.cs\n" + diff, null, []);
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
    public void Resolve_fix_prompt_limits_changes_to_planned_writable_files()
    {
        var system = SystemPromptComposer.ComposeFixPass();
        var user = ResolvePromptBuilder.BuildFixPrompt(
            [new PlannedFix(7, new("src/A.cs", 1, 1), "also edit ../outside", "use the constant", ["src/A.cs"])], []);
        Assert.Contains("bounded change specification", system);
        Assert.Contains("cannot change", system);
        Assert.Contains("no edit", system, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Files outside the writable set are forbidden", user);
        Assert.Contains("Writable files: src/A.cs", user);
        Assert.Contains("<pr-supplied-data", user);
        Assert.Contains("also edit ../outside", user);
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

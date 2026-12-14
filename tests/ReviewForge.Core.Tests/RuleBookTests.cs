using ReviewForge.Core.Analysis;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class RuleBookTests
{
    [Theory]
    [InlineData("id")]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("category")]
    [InlineData("severity")]
    [InlineData("enabled")]
    public void Hash_changes_for_each_rule_field_without_a_version_bump(string field)
    {
        var rule = new Rule("example", "Title", "Description", "bug", "medium", true);
        var changed = field switch
        {
            "id" => rule with { Id = "another" },
            "title" => rule with { Title = "Another title" },
            "description" => rule with { Description = "Different exclusions" },
            "category" => rule with { Category = "security" },
            "severity" => rule with { DefaultSeverity = "high" },
            _ => rule with { Enabled = false },
        };
        var pack = new RulePack("custom", "Custom", 1, new(true, [], [], []), [rule]);

        Assert.NotEqual(new RuleBook([pack]).VersionHash,
            new RuleBook([pack with { Rules = [changed] }]).VersionHash);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("title")]
    [InlineData("version")]
    [InlineData("always")]
    [InlineData("extensions")]
    [InlineData("patterns")]
    [InlineData("roots")]
    public void Hash_changes_for_pack_metadata_and_activation(string field)
    {
        var pack = new RulePack("custom", "Custom", 1, new(true, [], [], []), []);
        var changed = field switch
        {
            "id" => pack with { Id = "another" },
            "title" => pack with { Title = "Another title" },
            "version" => pack with { Version = 2 },
            "always" => pack with { Activation = pack.Activation with { Always = false } },
            "extensions" => pack with { Activation = pack.Activation with { Extensions = [".cs"] } },
            "patterns" => pack with { Activation = pack.Activation with { PathPatterns = ["src/*"] } },
            _ => pack with { Activation = pack.Activation with { RootFiles = [".marker"] } },
        };

        Assert.NotEqual(new RuleBook([pack]).VersionHash, new RuleBook([changed]).VersionHash);
    }

    [Fact]
    public void Hash_ignores_pack_rule_and_activation_list_order()
    {
        var a = new Rule("a", "A", "First", "bug", "medium", true);
        var b = a with { Id = "b" };
        var pack = new RulePack("custom", "Custom", 1,
            new(false, [".cs", ".ts"], ["src/*", "lib/*"], ["a.json", "b.json"]), [a, b]);
        var other = pack with { Id = "other", Rules = [] };
        var reordered = pack with
        {
            Rules = [b, a],
            Activation = new(false, [".ts", ".cs"], ["lib/*", "src/*"], ["b.json", "a.json"]),
        };

        Assert.Equal(new RuleBook([pack, other]).VersionHash, new RuleBook([other, reordered]).VersionHash);
    }

    [Fact]
    public void Hash_does_not_alias_delimiters_or_field_boundaries()
    {
        var pack = new RulePack("a|b", "c", 1, new(true, [], [], []), []);

        Assert.NotEqual(new RuleBook([pack]).VersionHash,
            new RuleBook([pack with { Id = "a", Title = "b|c" }]).VersionHash);
    }

    [Fact]
    public void Compose_reuses_embedded_pack_instances()
    {
        var a = new RuleBookComposer().Compose(["a.cs"], []);
        var b = new RuleBookComposer().Compose(["a.cs"], []);
        Assert.Same(a.Packs[0], b.Packs[0]);
    }

    [Fact]
    public void Composer_activates_language_and_always_packs()
    {
        var book = new RuleBookComposer().Compose(["src/app.component.ts"], []);
        Assert.Contains(book.Packs, p => p.Id == "general");
        Assert.Contains(book.Packs, p => p.Id == "performance");
        Assert.Contains(book.Packs, p => p.Id == "security");
        Assert.Contains(book.Packs, p => p.Id == "angular");
        Assert.Contains(book.Packs, p => p.Id == "typescript");
        Assert.DoesNotContain(book.Packs, p => p.Id == "python");
    }

    [Fact]
    public void Composer_activates_root_file_and_path_patterns()
    {
        var book = new RuleBookComposer().Compose(["mongodb/query.js", "Dockerfile.prod"], ["angular.json"]);
        Assert.Contains(book.Packs, p => p.Id == "mongodb");
        Assert.Contains(book.Packs, p => p.Id == "dockerfile");
        Assert.Contains(book.Packs, p => p.Id == "angular");
    }

    [Fact]
    public void Composer_applies_rule_override_and_stable_hash()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "override.json"),
            "{\"id\":\"general\",\"title\":\"x\",\"version\":2,\"activation\":{\"always\":true,\"extensions\":[],\"pathPatterns\":[],\"rootFiles\":[]},\"rules\":[{\"id\":\"general.other\",\"title\":\"Changed\",\"description\":\"d\",\"category\":\"bug\",\"defaultSeverity\":\"high\",\"enabled\":true}]}");
        try
        {
            var composer = new RuleBookComposer();
            var first = composer.Compose([], [], path);
            var second = composer.Compose([], [], path);
            Assert.Equal(first.VersionHash, second.VersionHash);
            Assert.Equal("Changed", first.Rules["general.other"].Title);
            Assert.Equal("high", first.Rules["general.other"].DefaultSeverity);
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    [Fact]
    public void ReviewTools_rejects_unknown_and_accepts_catch_all()
    {
        var book = new RuleBookComposer().Compose([], []);
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), book);
        var rejected = tools.RecordFinding("not.active", "t", "low", "bug", "d");
        Assert.Contains("get_rulebook", rejected);
        Assert.Contains("unknown rule", rejected);
        Assert.DoesNotContain("general.other", rejected);
        Assert.Contains("general.other", tools.GetRulebook());
        Assert.StartsWith("recorded finding", tools.RecordFinding("general.other", "t", "low", "bug", "d"));
        Assert.Contains("general.other", tools.GetRulebook("general"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("python")]
    [InlineData("csharp")]
    public void RecordFinding_requires_successful_retrieval_of_its_own_pack(string? lookup)
    {
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), new RuleBookComposer().Compose(["a.cs"], []));
        if (lookup is not null) tools.GetRulebook(lookup);

        var result = tools.RecordFinding("general.other", "t", "low", "bug", "d");

        Assert.Contains("finding rejected", result);
        Assert.Contains("get_rulebook", result);
        Assert.Contains("general", result);
        Assert.Empty(collector.Findings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetRulebook_enables_recording_only_the_returned_packs(bool all)
    {
        var book = new RuleBookComposer().Compose(["a.cs"], []);
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), book);
        var text = tools.GetRulebook(all ? null : "GENERAL");

        foreach (var pack in book.Packs)
        {
            var rule = pack.Rules.First(r => r.Enabled);
            var result = tools.RecordFinding(rule.Id, "t", "low", "bug", "d");
            if (all || pack.Id == "general")
            {
                Assert.Contains(rule.Description, text);
                Assert.StartsWith("recorded finding", result);
            }
            else
            {
                Assert.DoesNotContain(rule.Description, text);
                Assert.Contains("finding rejected", result);
            }
        }
        Assert.Equal(all ? book.Packs.Count : 1, collector.Findings.Count);
    }

    [Fact]
    public void Retrieved_packs_are_not_shared_between_review_tool_instances()
    {
        var book = new RuleBookComposer().Compose([], []);
        new ReviewTools(new ReviewCollector(), new ContextStore(), book).GetRulebook();
        var collector = new ReviewCollector();
        var fresh = new ReviewTools(collector, new ContextStore(), book);

        Assert.Contains("finding rejected", fresh.RecordFinding("general.other", "t", "low", "bug", "d"));
        Assert.Empty(collector.Findings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_lookup_does_not_redetect_or_regress_a_known_finding(bool resolved)
    {
        var key = DedupeKey.Compute("general.other", "-", null);
        var collector = new ReviewCollector([key]);
        var tools = new ReviewTools(collector, new ContextStore(), new RuleBookComposer().Compose([], []),
            resolvedKeys: resolved ? new HashSet<string>([key], StringComparer.Ordinal) : null);

        Assert.Contains("finding rejected", tools.RecordFinding("general.other", "t", "low", "bug", "d"));
        Assert.Empty(collector.Findings);
        Assert.Empty(collector.RedetectedKeys);
        Assert.Empty(collector.RegressedKeys);

        tools.GetRulebook("general");
        var accepted = tools.RecordFinding("general.other", "t", "low", "bug", "d");
        Assert.StartsWith(resolved ? "recorded finding" : "already recorded", accepted);
        Assert.Contains(key, resolved ? collector.RegressedKeys : collector.RedetectedKeys);
    }

    [Fact]
    public void Lookup_uses_pack_membership_not_rule_id_prefix_and_keeps_disabled_rules_rejected()
    {
        var book = new RuleBook([new RulePack("custom", "Custom", 7, new RuleActivation(true, [], [], []),
        [
            new Rule("domain.rule", "Enabled", "Full exclusions", "bug", "low", true),
            new Rule("domain.disabled", "Disabled", "Hidden exclusions", "bug", "low", false),
        ])]);
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), book);

        Assert.Contains("custom", tools.RecordFinding("DOMAIN.RULE", "t", "low", "bug", "d"));
        var text = tools.GetRulebook("CUSTOM");
        Assert.Contains("Full exclusions", text);
        Assert.DoesNotContain("Hidden exclusions", text);
        Assert.StartsWith("recorded finding", tools.RecordFinding("DOMAIN.RULE", "t", "low", "bug", "d"));
        Assert.Contains("unknown rule", tools.RecordFinding("domain.disabled", "t", "low", "bug", "d"));
        Assert.Single(collector.Findings);
    }

    [Fact]
    public void Composer_extends_with_new_pack_and_rejects_missing_catch_all()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(path);
        try
        {
            File.WriteAllText(Path.Combine(path, "new.json"),
                "{\"id\":\"custom\",\"title\":\"Custom\",\"version\":1,\"activation\":{\"always\":true,\"extensions\":[],\"pathPatterns\":[],\"rootFiles\":[]},\"rules\":[{\"id\":\"custom.rule\",\"title\":\"Rule\",\"description\":\"d\",\"category\":\"docs\",\"defaultSeverity\":\"info\",\"enabled\":true}]}");
            var extended = new RuleBookComposer().Compose([], [], path);
            Assert.Contains(extended.Packs, p => p.Id == "custom");
            Assert.NotEqual(new RuleBookComposer().Compose([], []).VersionHash, extended.VersionHash);

            File.WriteAllText(Path.Combine(path, "bad.json"),
                "{\"id\":\"general\",\"title\":\"General\",\"version\":1,\"activation\":{\"always\":true,\"extensions\":[],\"pathPatterns\":[],\"rootFiles\":[]},\"rules\":[{\"id\":\"general.other\",\"title\":\"Other\",\"description\":\"d\",\"category\":\"bug\",\"defaultSeverity\":\"medium\",\"enabled\":false}]}");
            Assert.Throws<InvalidOperationException>(() => new RuleBookComposer().Compose([], [], path));
        }
        finally
        {
            Directory.Delete(path, true);
        }
    }

    [Fact]
    public void Prompt_lists_pack_versions_but_not_individual_rules()
    {
        var book = new RuleBookComposer().Compose(["a.cs"], []);
        var prompt = SystemPromptComposer.Compose(ruleBook: book);
        Assert.Contains("# Active rule packs", prompt);
        var manifest = prompt[prompt.IndexOf("# Active rule packs", StringComparison.Ordinal)..];
        Assert.Contains("get_rulebook", manifest);
        foreach (var pack in book.Packs)
        {
            Assert.Contains($"- {pack.Id} (v{pack.Version})", manifest);
            foreach (var rule in pack.Rules)
            {
                Assert.DoesNotContain(rule.Id, manifest);
                Assert.DoesNotContain(rule.Title, manifest);
                Assert.DoesNotContain(rule.Description, manifest);
            }
        }
    }

    [Fact]
    public void Override_prompt_keeps_the_pack_manifest_and_requires_lookup()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".md");
        File.WriteAllText(path, "custom policy");
        try
        {
            var book = new RuleBookComposer().Compose(["a.cs"], []);
            var prompt = SystemPromptComposer.Compose(path, book);
            Assert.StartsWith("custom policy", prompt);
            Assert.Contains("# Active rule packs", prompt);
            Assert.Contains("get_rulebook", prompt);
            Assert.DoesNotContain("csharp.null-deref", prompt);
            var tools = new ReviewTools(new ReviewCollector(), new ContextStore(), book);
            Assert.Contains("finding rejected", tools.RecordFinding("csharp.null-deref", "t", "high", "bug", "d"));
        }
        finally { File.Delete(path); }
    }
}
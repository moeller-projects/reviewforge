using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.AutoFix.Fixers;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public class AutoFixFixerTests
{
    private const string Path = "src/file.txt";

    private static FixContext Ctx(string ruleId, string[] lines, int startLine, int endLine = -1)
        => new(
            new RichFinding
            {
                RuleId = ruleId,
                Title = "t",
                Severity = "medium",
                Category = "bug",
                Description = "d",
                Anchor = new FindingAnchor(Path, startLine, endLine < 0 ? startLine : endLine),
            },
            Path,
            lines,
            DiffIndex.Parse(string.Empty));

    [Fact]
    public void Homoglyph_replaces_mixed_script_identifier()
    {
        // "stаte" contains a Cyrillic 'а'.
        var fixer = new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier");
        var proposal = fixer.TryPropose(Ctx(fixer.RuleId, ["var stаte = 1;"], 1));
        Assert.NotNull(proposal);
        Assert.Equal("var state = 1;", proposal.Replacement);
        Assert.Equal(1, proposal.StartLine);
        Assert.Equal("homoglyph/mixed-script-identifier", fixer.RuleId);
    }

    [Fact]
    public void Homoglyph_declines_when_two_suspicious_tokens_on_line()
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier");
        Assert.Null(fixer.TryPropose(Ctx(fixer.RuleId, ["var stаte = pаuse;"], 1)));
    }

    [Fact]
    public void Homoglyph_declines_multi_line_anchor()
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/confusable-keyword");
        Assert.Null(fixer.TryPropose(Ctx(fixer.RuleId, ["stаte", "x"], 1, 2)));
    }

    [Fact]
    public void Homoglyph_declines_anchor_out_of_range()
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier");
        Assert.Null(fixer.TryPropose(Ctx(fixer.RuleId, ["ok"], 9)));
    }

    [Fact]
    public void Homoglyph_declines_when_token_occurs_on_another_line()
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier");
        Assert.Null(fixer.TryPropose(Ctx(fixer.RuleId, ["var stаte = 1;", "return stаte;"], 1)));
    }

    [Theory]
    [InlineData("var x = \"stаte\";")]
    [InlineData("var x = 'stаte';")]
    [InlineData("var x = \"prefix\\\" stаte\";")]
    public void Homoglyph_declines_token_inside_quotes(string line)
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier");
        Assert.Null(fixer.TryPropose(Ctx(fixer.RuleId, [line], 1)));
    }

    [Fact]
    public void Homoglyph_confusable_keyword_variant_registered_per_rule()
    {
        var fixer = new HomoglyphIdentifierFixer("homoglyph/confusable-keyword");
        Assert.Equal("homoglyph/confusable-keyword", fixer.RuleId);
    }

    [Fact]
    public void Registry_resolves_by_rule_id_case_insensitively()
    {
        var fixer = new StubFixer("rule");
        var registry = new FindingFixerRegistry([fixer]);
        Assert.True(registry.TryGet("rule", out var resolved));
        Assert.Same(fixer, resolved);
        Assert.True(registry.TryGet("RULE", out resolved));
        Assert.Same(fixer, resolved);
        Assert.Equal(["rule"], registry.RegisteredRuleIds);
    }

    [Fact]
    public void Registry_rejects_duplicate_rule_ids()
        => Assert.Throws<InvalidOperationException>(() => new FindingFixerRegistry([new StubFixer("rule"), new StubFixer("rule")]));

    [Fact]
    public void Registry_rejects_duplicate_rule_ids_case_insensitively()
        => Assert.Throws<InvalidOperationException>(() => new FindingFixerRegistry(
            [new StubFixer("rule"), new StubFixer("RULE")]));

    [Fact]
    public void AppliedFix_and_proposal_defaults()
    {
        var proposal = new FixProposal("f", 1, 1, "x", "r");
        Assert.Equal(FixOrigin.Deterministic, proposal.Origin);
        Assert.Null(proposal.SourceThreadId);
        var applied = new AppliedFix("k", proposal);

        Assert.Equal("k", applied.DedupeKey);
        var commanded = proposal with {Origin = FixOrigin.LlmCommanded, SourceThreadId = 7};
        Assert.Equal(7, commanded.SourceThreadId);
    }

    [Fact]
    public void FixProposal_enforces_command_origin_thread_pairing()
    {
        Assert.Throws<ArgumentException>(() => new FixProposal("f", 1, 1, "x", "r", FixOrigin.LlmCommanded));
        Assert.Throws<ArgumentException>(() => new FixProposal("f", 1, 1, "x", "r", FixOrigin.LlmCommanded, 0));
        Assert.Throws<ArgumentException>(() => new FixProposal("f", 1, 1, "x", "r", FixOrigin.Deterministic, 7));
        _ = new FixProposal("f", 1, 1, "x", "r", FixOrigin.LlmCommanded, 1);
    }
}

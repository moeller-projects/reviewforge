using ReviewForge.Core.Templates;
using Scriban;
using Scriban.Syntax;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class TextTemplateRendererTests
{
    [Fact]
    public void Embedded_templates_are_named_by_purpose_and_role()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer();
        Assert.Contains("senior code reviewer", renderer.Render("Prompts/review-system", new { HasOrgContext = false }));
        Assert.Contains("constrained fix-pass", renderer.Render("Prompts/fix-system"));
        Assert.Contains("resolve-triage agent", renderer.Render("Prompts/resolve-triage-system"));
        Assert.Contains("skeptical senior reviewer", renderer.Render("Prompts/verify-findings-instructions"));
    }

    [Fact]
    public void Every_embedded_template_has_valid_syntax()
    {
        var assembly = typeof(ScribanTextTemplateRenderer).Assembly;
        var names = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("ReviewForge.Core.Templates.", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var template = Template.Parse(reader.ReadToEnd(), name);
            Assert.False(template.HasErrors, string.Join("; ", template.Messages));
        }
    }

    [Fact]
    public void Missing_resource_fails_visibly()
        => Assert.Throws<InvalidOperationException>(() => new ScribanTextTemplateRenderer().Render("missing"));

    [Fact]
    public void Invalid_template_fails_visibly()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ => "{{ if }}");
        Assert.Throws<InvalidOperationException>(() => renderer.Render("invalid"));
    }

    [Theory]
    [InlineData("{{ missing }}")]
    [InlineData("{{ value.missing }}")]
    public void Missing_variables_and_members_fail_instead_of_omitting_text(string template)
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ => template);
        Assert.Throws<ScriptRuntimeException>(() => renderer.Render("strict", new { Value = new { Present = "yes" } }));
    }

    [Fact]
    public void Data_is_not_evaluated_or_escaped_and_line_endings_are_preserved()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ => "first\r\n{{ value }}\n");
        Assert.Equal("first\r\n{{ 1 + 1 }} <tag> `code`\n",
            renderer.Render("literal-data", new { Value = "{{ 1 + 1 }} <tag> `code`" }));
    }

    [Fact]
    public async Task Cached_template_uses_isolated_contexts_for_concurrent_renders()
    {
        var loads = 0;
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ =>
        {
            Interlocked.Increment(ref loads);
            return "{{ value }}";
        });
        var results = await Task.WhenAll(Enumerable.Range(0, 32).Select(value =>
            Task.Run(() => renderer.Render("shared", new { Value = value }))));
        Assert.Equal(Enumerable.Range(0, 32).Select(value => value.ToString()), results);
        Assert.Equal(1, loads);
    }

    [Fact]
    public void Rendering_does_not_silently_truncate_large_values_or_complete_collections()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ => "{{ value }}{{ for item in items }}x{{ end }}");
        var value = new string('a', 1_048_600);
        Assert.Equal(value + new string('x', 1_001),
            renderer.Render("complete", new { Value = value, Items = Enumerable.Range(0, 1_001).ToArray() }));
    }

    [Fact]
    public void Multi_line_values_are_not_auto_indented()
    {
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ => "  {{ value }}");
        Assert.Equal("  first\nsecond", renderer.Render("code", new { Value = "first\nsecond" }));
    }

    [Fact]
    public void Faulted_load_can_be_retried()
    {
        var loads = 0;
        ITextTemplateRenderer renderer = new ScribanTextTemplateRenderer(_ =>
            Interlocked.Increment(ref loads) == 1 ? "{{ if }}" : "ready");
        Assert.Throws<InvalidOperationException>(() => renderer.Render("retry"));
        Assert.Equal("ready", renderer.Render("retry"));
    }
}

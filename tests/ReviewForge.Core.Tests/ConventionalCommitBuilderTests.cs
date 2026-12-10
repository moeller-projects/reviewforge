using ReviewForge.Core.Commits;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ConventionalCommitBuilderTests
{
    private static readonly Guid RunId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    [Theory]
    [InlineData("bug", "fix")]
    [InlineData("security", "fix")]
    [InlineData("performance", "perf")]
    [InlineData("style", "style")]
    [InlineData("docs", "docs")]
    [InlineData("test", "test")]
    public void BuildResolve_maps_category_to_conventional_type(string category, string expectedType)
    {
        var message = ConventionalCommitBuilder.BuildResolve(
            RunId, 12, 7, category, "src/a.cs", "repair issue", "evidence");

        Assert.StartsWith($"{expectedType}(src): repair issue", message);
    }

    [Fact]
    public void BuildResolve_records_sorted_unique_thread_references_and_ai_label()
    {
        var message = ConventionalCommitBuilder.BuildResolve(
            RunId, 123, 7, "performance", "src/worker.cs", "avoid repeated work",
            "src/worker.cs:42 confirms repeated traversal", [9, 7, 9]);

        Assert.Contains("Refs: !123 thread 7\nRefs: !123 thread 9\n", message);
        Assert.Contains("ReviewForge-Run: " + RunId.ToString("D"), message);
        Assert.Contains("ReviewForge-Thread: 7", message);
        Assert.Contains("ReviewForge-Thread: 9", message);
        Assert.Contains("ReviewForge-AI-Drafted: true", message);
    }

    [Fact]
    public void BuildResolve_sanitizes_scope_and_collapses_newlines()
    {
        var message = ConventionalCommitBuilder.BuildResolve(
            RunId, 12, 7, "bug", "My Src/A.cs\nX-Injected: yes", "Add guard.\nInjected: no", "line one\nline two");

        Assert.StartsWith("fix(my-src): Add guard. Injected: no\n", message);
        Assert.DoesNotContain("\nInjected:", message);
        Assert.DoesNotContain("\nX-Injected:", message);
        Assert.Contains("line one line two", message);
    }

    [Fact]
    public void BuildResolve_bounds_subject_and_wraps_long_body_lines()
    {
        var rationale = string.Join(' ', Enumerable.Repeat("rationale", 30));
        var evidence = string.Join(' ', Enumerable.Repeat("evidence", 30));
        var message = ConventionalCommitBuilder.BuildResolve(
            RunId, 12, 7, "bug", "src/a.cs", rationale, evidence);
        var subject = ConventionalCommitBuilder.SubjectOf(message);

        Assert.True(subject.Length <= ConventionalCommitBuilder.MaxSubjectLength);
        Assert.False(subject.EndsWith('.'));
        Assert.All(message.Split('\n'), line => Assert.True(line.Length <= 72, $"line too long: {line}"));
        Assert.Contains("\n  ", message);
    }
}

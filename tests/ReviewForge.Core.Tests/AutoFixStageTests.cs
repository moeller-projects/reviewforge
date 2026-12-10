using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class AutoFixStageTests : IDisposable
{
    private static readonly PrKey Key = new("o", "p", "r", 1);
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-autofix-" + Guid.NewGuid().ToString("N"));

    public AutoFixStageTests() => Directory.CreateDirectory(_Root);

    public void Dispose()
    {
        if (Directory.Exists(_Root)) Directory.Delete(_Root, recursive: true);
    }

    private string WriteFile(string rel, params string[] lines)
    {
        var path = Path.Combine(_Root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static RichFinding Finding(string rule, string path, int line, string key)
        => new()
        {
            RuleId = rule, Title = "t", Severity = "medium", Category = "bug", Description = "d",
            Anchor = new FindingAnchor(path, line, line), DedupeKey = key,
        };

    private ReviewContext Ctx(PullRequest? pr = null)
        => new(Key, DateTimeOffset.UtcNow)
        {
            Fetch = new()
            {
                PullRequest = pr ?? new PullRequest(
                    1, "t", null, "head-sha", "base", "url", false, "creator-1", "PR Author"),
                ChangedFileManifest = [new ChangedFile("script.sh", ChangedFileType.Edit)],
            },
            Repository = new() {RepoDir = _Root, Diff = DiffIndex.Parse(string.Empty)},
        };

    private static AutoFixFindingsStage Stage(
        AutoFixOptions options,
        Func<string, string[]>? lineReader = null,
        IEnumerable<IFindingFixer>? fixers = null)
        => new(
            new FindingFixerRegistry(fixers ?? [LineRewriteFixer.QuoteShellVariables(), LineRewriteFixer.AddToCopy()]),
            options,
            NullLogger<AutoFixFindingsStage>.Instance,
            lineReader);

    private static AutoFixOptions Options(
        bool enabled = true,
        string[]? authors = null,
        string[]? rules = null,
        int maxFixes = 3,
        bool allowAllRules = false)
        => new()
        {
            Enabled = enabled,
            AllowedAuthors = authors ?? ["creator-1"],
            AllowedRuleIds = rules ?? ["bash.unquoted-vars"],
            AllowAllRules = allowAllRules,
            MaxFixesPerRun = maxFixes,
        };

    [Fact]
    public async Task Disabled_options_are_a_no_op()
    {
        var path = WriteFile("script.sh", "echo $name");
        var before = File.ReadAllBytes(path);
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(enabled: false)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("intruder-9", "PR Author")]
    [InlineData("creator-1", "spoofed display name")]
    [InlineData("creator-1", "PR Author")]
    public async Task Creator_id_must_match_a_non_empty_allowlist(string id, string name)
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx(new PullRequest(1, "t", null, "head", "base", "url", false, id, name));
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};
        string[] authors = name == "spoofed display name" ? [name] : id == "intruder-9" ? ["creator-1"] : [];

        await Stage(Options(authors: authors)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
    }

    [Fact]
    public async Task Allowlisted_finding_gets_a_suggestion_without_checkout_writes()
    {
        var path = WriteFile("script.sh", "echo $name");
        var before = File.ReadAllBytes(path);
        using var ctx = Ctx();
        var finding = Finding("bash.unquoted-vars", "script.sh", 1, "k1");
        ctx.Validation = ctx.Validation with {AcceptedFindings = [finding]};

        await Stage(Options()).ExecuteAsync(ctx, CancellationToken.None);

        var fix = Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("k1", fix.DedupeKey);
        Assert.Equal(FixOrigin.Deterministic, fix.Proposal.Origin);
        Assert.Equal("echo \"$name\"", fix.Proposal.Replacement);
        Assert.Same(fix, finding.AppliedFix);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task Duplicate_and_downgraded_findings_are_not_fixed()
    {
        WriteFile("script.sh", "echo $name");
        var duplicate = Finding("bash.unquoted-vars", "script.sh", 1, "duplicate");
        duplicate.Comparison = new("head-sha", FindingComparisonStatus.Duplicate, [7], "Same defect", DateTimeOffset.UtcNow);
        var downgraded = Finding("bash.unquoted-vars", "script.sh", 1, "downgraded");
        downgraded.AnchorDowngraded = true;
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [duplicate, downgraded]};

        await Stage(Options(), lineReader: _ => throw new InvalidOperationException("must not read"))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Unknown_rule_and_out_of_repo_paths_are_skipped()
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings =
            [
                Finding("unknown", "script.sh", 1, "unknown"),
                Finding("bash.unquoted-vars", "../outside.sh", 1, "outside"),
            ],
        };

        await Stage(Options(rules: ["unknown", "bash.unquoted-vars"])).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Missing_or_unreadable_files_are_skipped()
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings =
            [
                Finding("bash.unquoted-vars", "missing.sh", 1, "missing"),
                Finding("bash.unquoted-vars", "script.sh", 1, "unreadable"),
            ],
        };

        await Stage(Options(), lineReader: path => path.EndsWith("missing.sh", StringComparison.Ordinal)
                ? File.ReadAllLines(path)
                : throw new UnauthorizedAccessException())
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Fixer_decline_leaves_the_finding_unchanged()
    {
        WriteFile("script.sh", "echo \"$name\"");
        var ctx = Ctx();
        var finding = Finding("bash.unquoted-vars", "script.sh", 1, "k1");
        ctx.Validation = ctx.Validation with {AcceptedFindings = [finding]};

        await Stage(Options()).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(finding.AppliedFix);
    }

    [Fact]
    public async Task Allow_all_rules_uses_every_registered_fixer()
    {
        WriteFile("Dockerfile", "ADD app.txt /app/");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("docker.add-vs-copy", "Dockerfile", 1, "k1")]};

        await Stage(Options(rules: [], allowAllRules: true)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal("COPY app.txt /app/", Assert.Single(ctx.AutoFix.AppliedFixes).Proposal.Replacement);
    }

    [Fact]
    public async Task Max_fixes_budget_preserves_finding_order()
    {
        WriteFile("script.sh", "echo $one", "echo $two", "echo $three");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings =
            [
                Finding("bash.unquoted-vars", "script.sh", 1, "k1"),
                Finding("bash.unquoted-vars", "script.sh", 2, "k2"),
                Finding("bash.unquoted-vars", "script.sh", 3, "k3"),
            ],
        };

        await Stage(Options(maxFixes: 2)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(["k1", "k2"], ctx.AutoFix.AppliedFixes.Select(fix => fix.DedupeKey));
    }

}

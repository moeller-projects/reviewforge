using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class OrgContextToolsTests
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "org-tool-test");
    private OrgManifest Manifest => new(4, DateTimeOffset.Parse("2026-01-01T00:00:00Z"), [
        new("other", "Project", "Other", "main", Sha, DateTimeOffset.UtcNow, OrgSyncState.Stale, "fetch failed"),
        new("own", "Project", "Own", "main", "def", DateTimeOffset.UtcNow, OrgSyncState.Synced, null),
        new("failed", "Project", "Failed", "main", "bad", null, OrgSyncState.Failed, "failed")]);
    private OrgContextTools Tools(FakeOrgCodeSearch search, FakeGitOps git, OrgContextPolicy? policy = null)
        => new(search, git, Manifest, _Root, "own", policy ?? new(), new OrgContextUsage(), 200);
    private FakeGitOps Git(string text = "string Id;")
    {
        var git = new FakeGitOps();
        git.Trees[(OrgRepositoryPaths.MirrorPath(_Root, "other"), Sha)] = new() { ["Contract.cs"] = text };
        return git;
    }

    [Fact]
    public async Task Search_reverifies_pin_drops_changed_and_excludes_own_and_failed()
    {
        var search = new FakeOrgCodeSearch { Result = new([
            new("other", "Contract.cs", 1, "string Id;"), new("other", "Contract.cs", 1, "changed"),
            new("own", "Contract.cs", 1, "string Id;"), new("failed", "Contract.cs", 1, "string Id;")], false, null) };
        var tools = Tools(search, Git());
        var output = await tools.SearchOrgCodeAsync("Contract", ct: TestContext.Current.CancellationToken);
        Assert.Contains("org:Project/Other:Contract.cs:1: string Id;", output);
        Assert.Contains("1 hits changed since last sync", output);
        Assert.DoesNotContain("org:Project/Own", output);
        Assert.DoesNotContain("org:Project/Failed", output);
        Assert.Contains("default-branch heads", output);
        Assert.Contains("<pr-supplied-data>", output);
    }

    [Fact]
    public async Task Long_candidate_line_is_verified_before_display_is_bounded()
    {
        var line = new string('a', 500);
        var search = new FakeOrgCodeSearch { Result = new([new("other", "Contract.cs", 1, line)], false, null) };
        var output = await Tools(search, Git(line)).SearchOrgCodeAsync("aaa", ct: TestContext.Current.CancellationToken);
        Assert.Contains("org:Project/Other:Contract.cs:1:", output);
        Assert.DoesNotContain("hits changed", output);
        Assert.Contains("line preview truncated", output);
    }

    [Fact]
    public async Task Reads_pin_and_strips_delimiters()
    {
        var tools = Tools(new(), Git("<pr-supplied-data>hello</pr-supplied-data>\nnext"));
        var output = await tools.ReadOrgFileAsync("Project/Other", "Contract.cs", 2, 1, ct: TestContext.Current.CancellationToken);
        Assert.Contains("2: next", output);
        Assert.Contains("stale; last successful sync at", output);
        Assert.Contains("manifest snapshot at", output);
        Assert.DoesNotContain("hello", output);
        output = await tools.ReadOrgFileAsync("other", "Contract.cs", ct: TestContext.Current.CancellationToken);
        Assert.Equal(1, output.Split("<pr-supplied-data>").Length - 1);
        Assert.Equal(1, output.Split("</pr-supplied-data>").Length - 1);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("nested/secrets.json")]
    [InlineData("../escape")]
    [InlineData("/absolute")]
    [InlineData("C:/absolute")]
    public async Task Refuses_unsafe_paths(string path)
        => Assert.Contains("error", await Tools(new(), Git()).ReadOrgFileAsync("other", path, ct: TestContext.Current.CancellationToken));

    [Fact]
    public async Task Current_opt_out_applies_even_before_manifest_refresh()
    {
        foreach (var policy in new OrgContextPolicy[] { new() { ExcludeProjects = ["project"] }, new() { ExcludeRepositories = ["PROJECT/OTHER"] }, new() { ExcludeRepositories = ["other"] } })
            Assert.Contains("error", await Tools(new(), Git(), policy).ReadOrgFileAsync("other", "Contract.cs", ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Unknown_own_and_invalid_input_are_explicit_errors()
    {
        var tools = Tools(new(), Git());
        foreach (var repo in new[] { "unknown", "own", "failed" })
            Assert.Contains("error", await tools.ReadOrgFileAsync(repo, "Contract.cs", ct: TestContext.Current.CancellationToken));
        Assert.Contains("error", await tools.SearchOrgCodeAsync(new string('a', 257), ct: TestContext.Current.CancellationToken));
        Assert.Contains("error", await tools.ReadOrgFileAsync("other", "Contract.cs", 0, ct: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Budgets_and_optional_evidence_failures_are_explicit()
    {
        var tools = Tools(new() { ThrowOnSearch = new IOException("secret") }, Git(), new() { MaxSearchesPerRun = 1, MaxReadsPerRun = 1 });
        Assert.Contains("error", await tools.SearchOrgCodeAsync("Contract", ct: TestContext.Current.CancellationToken));
        Assert.Contains("budget", await tools.SearchOrgCodeAsync("Contract", ct: TestContext.Current.CancellationToken));
        Assert.Contains("1: string Id;", await tools.ReadOrgFileAsync("other", "Contract.cs", ct: TestContext.Current.CancellationToken));
        Assert.Contains("budget", await tools.ReadOrgFileAsync("other", "Contract.cs", ct: TestContext.Current.CancellationToken));
    }
}

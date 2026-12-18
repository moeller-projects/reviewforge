using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ExternalRepositoryToolsTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-ext-tools-" + Guid.NewGuid().ToString("N"));
    private readonly PrKey _Pr = new("org", "project", "current", 1);

    [Fact]
    public async Task Discovery_is_paged_and_tools_preserve_guards_limits_and_evidence_metadata()
    {
        var source = new FakeOrganizationRepositorySource();
        source.Inventory = new([
            new("org", "project", "current", "Current", "https://example/current", "refs/heads/main", "pr-head"),
            new("org", "project", "other", "Other", "https://example/other", "refs/heads/main", "other-head")], true);
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        var tools = new ExternalRepositoryTools(cache, _Pr, new AgentOptions { ReadMaxLines = 1 });
        Assert.Contains("unavailable", tools.ReadFile("missing", "a.cs"));
        Assert.Contains("refused", tools.ReadFile("current", "a.cs"));
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        using (var snapshot = cache.Acquire("org", "current", "other")!)
        {
            File.WriteAllText(Path.Combine(snapshot.Root, "a.cs"), "first\nsecond\n");
            File.WriteAllText(Path.Combine(snapshot.Root, ".env"), "SECRET=hidden");
        }
        using var list = JsonDocument.Parse(tools.List());
        Assert.Equal(1, list.RootElement.GetProperty("total").GetInt32());
        Assert.Single(list.RootElement.GetProperty("repositories").EnumerateArray());
        Assert.Contains("\"repositories\":[]", tools.List(100, 1));
        Assert.Contains("other-head", tools.ReadFile("other", "a.cs"));
        Assert.Contains("1: first", tools.ReadFile("other", "a.cs"));
        Assert.DoesNotContain("2: second", tools.ReadFile("other", "a.cs"));
        Assert.Contains("access denied", tools.ReadFile("other", "../escape"));
        Assert.DoesNotContain("SECRET", tools.ReadFile("other", ".env"));
        Assert.Contains("a.cs:1", tools.Grep("first", repositoryId: "other", cancellationToken: TestContext.Current.CancellationToken));
        Assert.DoesNotContain("SECRET", tools.Grep("SECRET", repositoryId: "other", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unavailable", tools.Grep(".", repositoryId: "missing", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("refused", tools.Grep(".", repositoryId: "CURRENT", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("invalid glob", tools.Grep(".", repositoryId: "other", glob: "linked/*.txt",
            cancellationToken: TestContext.Current.CancellationToken));
        source.ThrowOnGetRepositories = new IOException();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Contains("stale", tools.ReadFile("other", "a.cs"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => tools.Grep("first", repositoryId: "other", cancellationToken: cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => tools.Grep("first", cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task Canonical_pr_identity_excludes_renamed_repository_even_when_inventory_refresh_fails()
    {
        var source = new FakeOrganizationRepositorySource { Inventory = new([
            new("org", "project", "canonical-id", "OldName", "https://example/repo", "refs/heads/main", "head")], true) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        string? canonical = null;
        var tools = new ExternalRepositoryTools(cache, new("org", "project", "NewName", 1), new(), () => canonical);
        Assert.Contains("unavailable", tools.List());
        Assert.Contains("unavailable", tools.ReadFile("canonical-id", "file.cs"));
        Assert.Contains("unavailable", tools.Grep(".", repositoryId: "canonical-id", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unavailable", tools.Grep(".", cancellationToken: TestContext.Current.CancellationToken));
        canonical = "canonical-id";
        source.ThrowOnGetRepositories = new IOException();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"total\":0", tools.List());
        Assert.Contains("refused", tools.ReadFile("canonical-id", "file.cs"));
        Assert.Contains("refused", tools.Grep(".", repositoryId: "canonical-id", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(int.MaxValue)]
    [InlineData(int.MaxValue - 50)]
    public void Out_of_range_pagination_never_returns_a_negative_next_offset(int offset)
    {
        var cache = new ExternalRepositoryCache(new FakeOrganizationRepositorySource(), new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        var tools = new ExternalRepositoryTools(cache, _Pr, new());
        using var result = JsonDocument.Parse(tools.List(offset));
        Assert.Equal(offset, result.RootElement.GetProperty("offset").GetInt32());
        Assert.Empty(result.RootElement.GetProperty("repositories").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("nextOffset").ValueKind);
    }

    [Fact]
    public async Task Omitted_repository_id_searches_all_external_repositories_with_metadata_and_unavailable_results()
    {
        var repositories = Enumerable.Range(0, 105).Select(i => new OrganizationRepository("org", "project", $"repo{i}",
            $"Repo {i:D3}", $"https://example/repo{i}", "refs/heads/main", $"head{i}")).ToArray();
        var source = new FakeOrganizationRepositorySource { Inventory = new([
            .. repositories,
            new("org", "project", "current", "Current", "https://example/current", "refs/heads/main", "current-head"),
            new("foreign", "project", "foreign", "Foreign", "https://example/foreign", "refs/heads/main", "foreign-head"),
            new("org", "project", "unavailable", "Unavailable", "https://example/unavailable", null, null),
            new("org", "project", "no-match", "No match", "https://example/no-match", "refs/heads/main", "quiet-head")], true) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        foreach (var repo in cache.List("org", "current"))
        {
            using var snapshot = cache.Acquire("org", "current", repo.Id);
            if (snapshot is null) continue;
            Directory.CreateDirectory(Path.Combine(snapshot.Root, "src"));
            File.WriteAllText(Path.Combine(snapshot.Root, "src", "code.cs"), repo.Id == "no-match" ? "quiet" : "needle");
        }
        source.Inventory = source.Inventory with { Repositories = source.Inventory.Repositories.Select(r =>
            r.Id == "repo0" ? r with { Error = "head check failed" } : r).ToArray() };
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var tools = new ExternalRepositoryTools(cache, _Pr, new() { GrepMaxMs = 60_000 });
        using var firstPage = JsonDocument.Parse(tools.List());
        Assert.Equal(100, firstPage.RootElement.GetProperty("nextOffset").GetInt32());
        using var lastPage = JsonDocument.Parse(tools.List(100));
        Assert.Equal(7, lastPage.RootElement.GetProperty("repositories").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, lastPage.RootElement.GetProperty("nextOffset").ValueKind);
        using var result = JsonDocument.Parse(tools.Grep("needle", path: "src", glob: "*.cs",
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(107, result.RootElement.GetProperty("total").GetInt32());
        Assert.Empty(result.RootElement.GetProperty("unsearchedRepositoryIds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("truncation").ValueKind);
        var results = result.RootElement.GetProperty("repositories").EnumerateArray().ToArray();
        Assert.Equal(107, results.Length);
        Assert.DoesNotContain(results, r => r.GetProperty("repository").GetProperty("Id").GetString() is "current" or "foreign");
        foreach (var repo in repositories)
        {
            var item = Assert.Single(results, r => r.GetProperty("repository").GetProperty("Id").GetString() == repo.Id);
            Assert.Contains("src/code.cs:1: needle", item.GetProperty("content").GetString());
            Assert.Equal(repo.HeadSha, item.GetProperty("repository").GetProperty("CommitSha").GetString());
            Assert.Equal(repo.Id == "repo0" ? "stale" : "ready", item.GetProperty("repository").GetProperty("State").GetString());
        }
        Assert.Contains("external repository unavailable", results.Single(r =>
            r.GetProperty("repository").GetProperty("Id").GetString() == "unavailable").GetProperty("content").GetString());
        Assert.Equal("no matches", results.Single(r =>
            r.GetProperty("repository").GetProperty("Id").GetString() == "no-match").GetProperty("content").GetString());
    }

    [Theory]
    [InlineData(false, "budget-lines")]
    [InlineData(true, "budget-matches")]
    public async Task Broad_grep_shares_budgets_reports_unsearched_repositories_and_releases_leases(bool matchCap, string truncation)
    {
        var source = new FakeOrganizationRepositorySource { Inventory = new(Enumerable.Range(0, 3).Select(i =>
            new OrganizationRepository("org", "project", $"repo{i}", $"Repo {i}", "https://example/repo", "refs/heads/main", "head")).ToArray(), true) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var roots = new List<string>();
        foreach (var repo in cache.List("org", "current"))
        {
            using var snapshot = cache.Acquire("org", "current", repo.Id)!;
            roots.Add(snapshot.Root);
            File.WriteAllLines(Path.Combine(snapshot.Root, "hits.cs"), Enumerable.Repeat("needle", matchCap ? RepoReadTools.MaxMatches - 1 : 2));
        }
        var tools = new ExternalRepositoryTools(cache, _Pr, new() { GrepMaxLines = matchCap ? 1000 : 4, GrepMaxMs = 60_000 });
        using var result = JsonDocument.Parse(tools.Grep("needle", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(truncation, result.RootElement.GetProperty("truncation").GetString());
        var results = result.RootElement.GetProperty("repositories").EnumerateArray().ToArray();
        Assert.Equal(2, results.Length);
        Assert.Equal("repo2", Assert.Single(result.RootElement.GetProperty("unsearchedRepositoryIds").EnumerateArray()).GetString());
        var matches = results.Sum(r => r.GetProperty("content").GetString()!.Split('\n').Count(l => l.StartsWith("hits.cs:")));
        Assert.Equal(matchCap ? RepoReadTools.MaxMatches : 3, matches);
        source.Inventory = source.Inventory with { Repositories = source.Inventory.Repositories.Select(r => r with { AccessDenied = true }).ToArray() };
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.All(roots, root => Assert.False(Directory.Exists(root)));
    }

    [Fact]
    public void Broad_grep_with_no_known_repositories_returns_an_empty_inventory()
    {
        var cache = new ExternalRepositoryCache(new FakeOrganizationRepositorySource(), new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        var tools = new ExternalRepositoryTools(cache, _Pr, new());
        using var result = JsonDocument.Parse(tools.Grep("needle", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(0, result.RootElement.GetProperty("total").GetInt32());
        Assert.Empty(result.RootElement.GetProperty("repositories").EnumerateArray());
        Assert.Empty(result.RootElement.GetProperty("unsearchedRepositoryIds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("truncation").ValueKind);
    }

    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
}

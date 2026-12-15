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
        Assert.Contains("a.cs:1", tools.Grep("other", "first", cancellationToken: TestContext.Current.CancellationToken));
        Assert.DoesNotContain("SECRET", tools.Grep("other", "SECRET", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("unavailable", tools.Grep("missing", ".", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("refused", tools.Grep("CURRENT", ".", cancellationToken: TestContext.Current.CancellationToken));
        source.ThrowOnGetRepositories = new IOException();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Contains("stale", tools.ReadFile("other", "a.cs"));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => tools.Grep("other", "first", cancellationToken: cancelled.Token));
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
        Assert.Contains("unavailable", tools.Grep("canonical-id", ".", cancellationToken: TestContext.Current.CancellationToken));
        canonical = "canonical-id";
        source.ThrowOnGetRepositories = new IOException();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"total\":0", tools.List());
        Assert.Contains("refused", tools.ReadFile("canonical-id", "file.cs"));
        Assert.Contains("refused", tools.Grep("canonical-id", ".", cancellationToken: TestContext.Current.CancellationToken));
    }

    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
}

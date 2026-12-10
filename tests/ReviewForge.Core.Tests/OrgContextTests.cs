using System.Text.Json;
using Xunit;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;

namespace ReviewForge.Core.Tests;

public sealed class OrgContextTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "org-tests-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
    private static RepositoryInfo Repo(string id = "repo") => new("org", "project-id", "Project", id, "Repo", "refs/heads/main", "https://example.test/repo", 100, false);
    private static OrgManifestEntry Entry(string id = "repo", DateTimeOffset? at = null) => new(id, "Project", "Repo", "refs/heads/main", "abc", at, OrgSyncState.Synced, null);

    [Fact]
    public async Task Store_missing_round_trip_version_and_atomic_move()
    {
        var fs = new FakeWorkspaceFs();
        var store = new OrgManifestStore(fs, _Root);
        Assert.Empty((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries);
        var saved = await store.SaveAsync(new(0, DateTimeOffset.MinValue, [Entry()]), TestContext.Current.CancellationToken);
        Assert.Equal(1, saved.Version);
        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(saved.Version, loaded.Version);
        Assert.Equal("abc", Assert.Single(loaded.Entries).HeadSha);
        Assert.Equal(1, fs.MoveFileCalls);
        Assert.False(File.Exists(Path.Combine(_Root, "org", "manifest.json.tmp")));
        await File.WriteAllTextAsync(Path.Combine(_Root, "org", "manifest.json"), "not-json", TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<JsonException>(() => store.LoadAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true, "refs/heads/main", 100, "disabled")]
    [InlineData(false, null, 100, "no-default-branch")]
    [InlineData(false, "refs/heads/main", 3000000000L, "too-large")]
    public void Planner_skip_reasons(bool disabled, string? branch, long size, string reason)
    {
        var repo = Repo() with { IsDisabled = disabled, DefaultBranch = branch, SizeBytes = size };
        var action = Assert.Single(OrgSyncPlanner.Plan(new([repo], true, []), OrgManifest.Empty, new()).Actions);
        Assert.Equal(OrgSyncActionKind.Skip, action.Kind);
        Assert.Equal(reason, action.Reason);
    }

    [Fact]
    public void Planner_clones_updates_excludes_and_preserves_incomplete_catalog()
    {
        var manifest = new OrgManifest(1, DateTimeOffset.UtcNow, [Entry(at: DateTimeOffset.UtcNow.AddDays(-1)), Entry("gone", DateTimeOffset.UtcNow.AddDays(-1))]);
        var complete = OrgSyncPlanner.Plan(new([Repo(), Repo("new")], true, []), manifest, new());
        Assert.Equal("new", complete.Actions[0].RepositoryId);
        Assert.Contains(complete.Actions, a => a.Kind == OrgSyncActionKind.Clone);
        Assert.Contains(complete.Actions, a => a.Kind == OrgSyncActionKind.Update);
        Assert.Contains(complete.Actions, a => a.Kind == OrgSyncActionKind.Remove && a.RepositoryId == "gone");
        var incomplete = OrgSyncPlanner.Plan(new([], false, ["unavailable"]), manifest, new());
        Assert.Empty(incomplete.Actions);
        var excluded = OrgSyncPlanner.Plan(new([Repo()], false, []), manifest, new() { ExcludeProjects = ["project"] });
        Assert.DoesNotContain(excluded.Actions, a => a.Kind == OrgSyncActionKind.Remove);
        Assert.Equal("excluded", Assert.Single(excluded.Actions).Reason);
    }

    [Fact]
    public void Planner_orders_oldest_and_matches_repo_exclusions()
    {
        var old = Entry("old", DateTimeOffset.UtcNow.AddDays(-2));
        var recent = Entry("recent", DateTimeOffset.UtcNow);
        var plan = OrgSyncPlanner.Plan(new([Repo("recent"), Repo("old")], true, []), new(1, DateTimeOffset.UtcNow, [recent, old]), new());
        Assert.Equal("old", plan.Actions[0].RepositoryId);
        foreach (var filter in new[] { "REPO", "project/repo" })
        {
            var excluded = OrgSyncPlanner.Plan(new([Repo()], true, []), OrgManifest.Empty, new() { ExcludeRepositories = [filter] });
            Assert.Equal("excluded", Assert.Single(excluded.Actions).Reason);
        }
    }
}

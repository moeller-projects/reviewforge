using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class OrgSyncServiceTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "org-sync-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
    private static RepositoryInfo Repo => new("org", "project", "Project", "repo", "Repo", "refs/heads/main", "https://example.test/repo", 100, false);
    private OrgSyncService Service(FakeGitOps git, FakeRepositoryCatalog catalog, OrgManifestStore store)
        => new(catalog, git, new FakeWorkspaceFs(), store, _Root, null, new());

    [Fact]
    public async Task New_repo_fetches_pinned_tip_and_checks_out_once()
    {
        var git = new FakeGitOps { RemoteTip = "abc" };
        var store = new OrgManifestStore(new FakeWorkspaceFs(), _Root);
        var service = Service(git, new() { Repositories = [Repo] }, store);
        await service.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal("abc", Assert.Single(git.Checkouts));
        Assert.Equal(("abc", "abc"), Assert.Single(git.EnsuredCommits));
        Assert.Equal("abc", Assert.Single((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries).HeadSha);
        Directory.CreateDirectory(Path.Combine(_Root, "org", "trees", "repo"));
        await service.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Single(git.Checkouts);
    }

    [Fact]
    public async Task Cancellation_checkpoints_completed_repositories_before_stopping()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var starts = 0;
        var git = new FakeGitOps { BeforeClone = token =>
        {
            if (++starts == 2) cts.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        } };
        var store = new OrgManifestStore(new FakeWorkspaceFs(), _Root);
        using var service = new OrgSyncService(new FakeRepositoryCatalog { Repositories = [Repo, Repo with { RepositoryId = "second" }] },
            git, new FakeWorkspaceFs(), store, _Root, null, new() { SyncConcurrency = 1 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SyncAsync(cts.Token));
        var entry = Assert.Single((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries);
        Assert.Equal("repo", entry.RepositoryId);
        Assert.Equal(OrgSyncState.Synced, entry.State);
        Assert.Single(git.Checkouts);
    }

    [Fact]
    public async Task Failed_update_retains_old_pin_and_successful_sync_time()
    {
        var fs = new FakeWorkspaceFs();
        var store = new OrgManifestStore(fs, _Root);
        var oldTime = DateTimeOffset.UtcNow.AddDays(-1);
        await store.SaveAsync(new(0, oldTime, [new("repo", "Project", "Repo", "refs/heads/main", "old", oldTime, OrgSyncState.Synced, null)]), TestContext.Current.CancellationToken);
        var git = new FakeGitOps { BeforeClone = _ => throw new IOException("failure") };
        await Service(git, new() { Repositories = [Repo] }, store).SyncAsync(TestContext.Current.CancellationToken);
        var entry = Assert.Single((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries);
        Assert.Equal(OrgSyncState.Stale, entry.State);
        Assert.Equal("old", entry.HeadSha);
        Assert.Equal(oldTime, entry.SyncedAt);
    }

    [Fact]
    public async Task Failed_removal_disables_evidence_even_when_tree_cannot_be_deleted()
    {
        var fs = new FakeWorkspaceFs { ThrowOnDeleteDirectory = new IOException("locked") };
        var store = new OrgManifestStore(fs, _Root);
        await store.SaveAsync(new(0, DateTimeOffset.UtcNow, [new("repo", "Project", "Repo", "main", "abc", DateTimeOffset.UtcNow, OrgSyncState.Synced, null)]), TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(_Root, "org", "trees", "repo"));
        using var service = new OrgSyncService(new FakeRepositoryCatalog(), new FakeGitOps(), fs, store, _Root, null, new());
        await service.SyncAsync(TestContext.Current.CancellationToken);
        var entry = Assert.Single((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries);
        Assert.Equal(OrgSyncState.Skipped, entry.State);
        Assert.Null(entry.HeadSha);
        Assert.Equal("remove-failed", entry.Reason);
    }

    [Fact]
    public async Task Remove_only_deletes_search_tree_not_shared_mirror()
    {
        var fs = new FakeWorkspaceFs();
        var store = new OrgManifestStore(fs, _Root);
        await store.SaveAsync(new(0, DateTimeOffset.UtcNow, [new("repo", "Project", "Repo", "main", "abc", DateTimeOffset.UtcNow, OrgSyncState.Synced, null)]), TestContext.Current.CancellationToken);
        Directory.CreateDirectory(Path.Combine(_Root, "org", "trees", "repo"));
        Directory.CreateDirectory(OrgRepositoryPaths.MirrorPath(_Root, "repo"));
        await Service(new(), new(), store).SyncAsync(TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(Path.Combine(_Root, "org", "trees", "repo")));
        Assert.True(Directory.Exists(OrgRepositoryPaths.MirrorPath(_Root, "repo")));
        Assert.Empty((await store.LoadAsync(TestContext.Current.CancellationToken)).Entries);
    }
}

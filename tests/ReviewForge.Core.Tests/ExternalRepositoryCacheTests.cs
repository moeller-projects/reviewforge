using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ExternalRepositoryCacheTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-external-" + Guid.NewGuid().ToString("N"));
    private readonly FakeOrganizationRepositorySource _Source = new();
    private readonly FakeGitOps _Git = new();
    private readonly FakeWorkspaceFs _Fs = new();
    private readonly FakeTimeProvider _Clock = new();
    private static readonly OrganizationRepository Repo = new("org", "project", "repo", "Contracts", "https://example/repo", "refs/heads/main", "head1");
    private ExternalRepositoryCache Cache() => new(_Source, _Git, _Fs, _Root, clock: _Clock);
    private void Inventory(params OrganizationRepository[] repos) => _Source.Inventory = new(repos, true);

    [Fact]
    public async Task Discovers_all_repositories_but_scopes_listing_and_direct_access()
    {
        Inventory(Repo, Repo with { Id = "current" }, Repo with { Organization = "other", Id = "foreign" });
        var cache = Cache();
        Assert.Empty(cache.List("org", "current"));
        Assert.Null(cache.Acquire("org", "current", "repo"));
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var info = Assert.Single(cache.List("ORG", "CURRENT"));
        Assert.Equal("repo", info.Id);
        Assert.Equal("ready", info.State);
        Assert.Equal("head1", info.CommitSha);
        Assert.Equal(_Clock.GetUtcNow(), info.LastCheckedAt);
        Assert.Null(cache.Acquire("org", "current", "current"));
        Assert.Null(cache.Acquire("org", "current", "foreign"));
        Assert.Null(cache.Acquire("org", "current", "missing"));
        using var snapshot = cache.Acquire("org", "current", "REPO");
        Assert.NotNull(snapshot);
        Assert.True(Directory.Exists(snapshot.Root));
        Assert.Equal(3, _Git.Checkouts.Count);
        Assert.Empty(_Git.Commits);
        Assert.Empty(_Git.PushAttempts);
    }

    [Fact]
    public async Task Exclusion_handles_guid_aliases_and_project_scoped_repository_names()
    {
        var id = Guid.NewGuid();
        Inventory(Repo with { Id = id.ToString(), Name = "Current" }, Repo with { Id = "sibling", Name = "Current", Project = "other-project" });
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(cache.List("org", id.ToString("B")));
        Assert.Null(cache.Acquire("org", id.ToString("B"), id.ToString()));
        Assert.Single(cache.List("org", "current", "project"));
        Assert.Null(cache.Acquire("org", "current", id.ToString(), "PROJECT"));
        using var sibling = cache.Acquire("org", "current", "sibling", "project");
        Assert.NotNull(sibling);
    }

    [Fact]
    public async Task Successful_pass_cleans_abandoned_snapshots_without_deleting_live_reads()
    {
        var abandoned = Path.Combine(_Root, "snapshots", "abandoned");
        Directory.CreateDirectory(abandoned);
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(abandoned));
        using var active = cache.Acquire("org", "current", "repo")!;
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.True(Directory.Exists(active.Root));
    }

    [Fact]
    public async Task Changed_heads_swap_atomically_and_old_reads_keep_their_copy_until_disposal()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var old = cache.Acquire("org", "current", "repo")!;
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Single(_Git.Checkouts);
        Inventory(Repo with { HeadSha = "head2", DefaultBranch = "refs/heads/trunk" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        using var latest = cache.Acquire("org", "current", "repo")!;
        Assert.Equal("head2", latest.Info.CommitSha);
        Assert.Equal("refs/heads/trunk", latest.Info.DefaultBranch);
        Assert.NotEqual(old.Root, latest.Root);
        Assert.True(Directory.Exists(old.Root));
        old.Dispose();
        old.Dispose();
        Assert.False(Directory.Exists(old.Root));
        Assert.True(Directory.Exists(latest.Root));
    }

    [Fact]
    public async Task Failed_refresh_serves_explicitly_stale_copy_and_success_recovers()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        _Clock.Advance(TimeSpan.FromDays(10));
        Inventory(Repo with { HeadSha = "head2" });
        _Git.BeforeClone = _ => throw new IOException("sensitive failure");
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        using (var stale = cache.Acquire("org", "current", "repo")!)
        {
            Assert.Equal("stale", stale.Info.State);
            Assert.Equal("head1", stale.Info.CommitSha);
            Assert.Equal(_Clock.GetUtcNow() - TimeSpan.FromDays(10), stale.Info.LastCheckedAt);
            Assert.DoesNotContain("sensitive", stale.Info.Error);
        }
        _Git.BeforeClone = null;
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("ready", Assert.Single(cache.List("org", "current")).State);
        Assert.Single(Directory.GetDirectories(Path.Combine(_Root, "snapshots"), "*", SearchOption.TopDirectoryOnly));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queued_repositories_report_known_staleness_before_unrelated_downloads(bool headCheckFails)
    {
        var unchanged = Repo with { Id = "unchanged" };
        Inventory(Repo, unchanged);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var checkedAt = _Clock.GetUtcNow();
        _Clock.Advance(TimeSpan.FromHours(1));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _Git.BeforeClone = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        Inventory(Repo with { Id = "first" },
            Repo with { HeadSha = headCheckFails ? null : "head2", Error = headCheckFails ? "sensitive failure" : null },
            unchanged, Repo with { Id = "failed-new", HeadSha = null, Error = "sensitive failure" });
        var refresh = cache.RefreshAsync(TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            using var queued = cache.Acquire("org", "current", "repo");
            Assert.NotNull(queued);
            Assert.Equal("stale", queued.Info.State);
            Assert.Equal("head1", queued.Info.CommitSha);
            Assert.Equal(checkedAt, queued.Info.LastCheckedAt);
            Assert.DoesNotContain("sensitive", queued.Info.Error);
            Assert.True(Directory.Exists(queued.Root));
            var listed = cache.List("org", "current");
            Assert.Equal("stale", listed.Single(r => r.Id == "repo").State);
            Assert.Equal("ready", listed.Single(r => r.Id == "unchanged").State);
            Assert.Equal("syncing", listed.Single(r => r.Id == "first").State);
            Assert.Equal("unavailable", listed.Single(r => r.Id == "failed-new").State);
            Assert.Null(cache.Acquire("org", "current", "failed-new"));
        }
        finally { release.TrySetResult(); await refresh; }
        var updated = cache.List("org", "current").Single(r => r.Id == "repo");
        Assert.Equal(headCheckFails ? "stale" : "ready", updated.State);
        Assert.Equal(headCheckFails ? "head1" : "head2", updated.CommitSha);
    }

    [Fact]
    public async Task Confirmed_denial_is_applied_before_unrelated_downloads()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _Git.BeforeClone = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        Inventory(Repo with { Id = "first", HeadSha = "new" }, Repo with { AccessDenied = true });
        var refresh = cache.RefreshAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        try { Assert.Null(cache.Acquire("org", "current", "repo")); }
        finally { release.SetResult(); await refresh; }
    }

    [Fact]
    public async Task Project_guid_with_repository_name_still_excludes_the_current_repository()
    {
        var projectId = Guid.NewGuid();
        Inventory(Repo with { ProjectId = projectId.ToString() });
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(cache.List("org", "Contracts", projectId.ToString("B")));
        Assert.Null(cache.Acquire("org", "Contracts", "repo", projectId.ToString()));
    }

    [Fact]
    public async Task Partial_inventory_scopes_authoritative_removals_and_denials()
    {
        Inventory(Repo, Repo with { Id = "other", Project = "other-project" });
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        _Source.Inventory = new([], false, AuthoritativeProjects: new HashSet<string> { "project" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(cache.Acquire("org", "current", "repo"));
        Assert.Equal("stale", Assert.Single(cache.List("org", "current")).State);
        _Source.Inventory = new([], false, DeniedProjects: new HashSet<string> { "OTHER-PROJECT" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(cache.Acquire("org", "current", "other"));
        Inventory(Repo);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        _Source.Inventory = new([], false, AccessDenied: true);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(cache.Acquire("org", "current", "repo"));
    }

    [Fact]
    public async Task Repository_and_project_renames_update_identity_even_when_the_head_check_fails()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Inventory(Repo with { Name = "Renamed", Project = "RenamedProject", Error = "head unavailable" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(cache.List("org", "Renamed", "RenamedProject"));
        Assert.Null(cache.Acquire("org", "Renamed", "repo", "RenamedProject"));
        Assert.Equal("stale", Assert.Single(cache.List("org", "different")).State);
    }

    [Fact]
    public async Task Initial_failures_and_missing_branches_are_unavailable_not_empty_matches()
    {
        Inventory(Repo, Repo with { Id = "empty", HeadSha = null }, Repo with { Id = "no-default", DefaultBranch = null });
        _Git.BeforeClone = _ => throw new IOException();
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.All(cache.List("org", "current"), info => Assert.Equal("unavailable", info.State));
        Assert.Null(cache.Acquire("org", "current", "repo"));
        Assert.Null(cache.Acquire("org", "current", "empty"));
    }

    [Fact]
    public async Task Incomplete_or_failed_inventory_preserves_stale_copies_but_authoritative_removal_disables_them()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        _Source.Inventory = new([], false);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("stale", Assert.Single(cache.List("org", "current")).State);
        _Source.ThrowOnGetRepositories = new IOException("secret");
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("stale", Assert.Single(cache.List("org", "current")).State);
        _Source.ThrowOnGetRepositories = null;
        Inventory();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Empty(cache.List("org", "current"));
        Assert.Null(cache.Acquire("org", "current", "repo"));
    }

    [Fact]
    public async Task Explicit_denial_removes_cached_access_and_head_errors_retain_stale_evidence()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Inventory(Repo with { Error = "head failed" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("stale", Assert.Single(cache.List("org", "current")).State);
        Inventory(Repo with { AccessDenied = true });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("unavailable", Assert.Single(cache.List("org", "current")).State);
        Assert.Null(cache.Acquire("org", "current", "repo"));
        Inventory(Repo);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Inventory(Repo with { HeadSha = null });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Null(cache.Acquire("org", "current", "repo"));
    }

    [Fact]
    public async Task Updating_repository_remains_readable_and_new_repositories_show_syncing()
    {
        Inventory(Repo);
        var cache = Cache();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _Git.BeforeClone = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        var refresh = cache.RefreshAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("syncing", Assert.Single(cache.List("org", "current")).State);
        Assert.Null(cache.Acquire("org", "current", "repo"));
        release.SetResult();
        await refresh;
        Assert.Equal("ready", Assert.Single(cache.List("org", "current")).State);
    }

    [Fact]
    public async Task Cancellation_propagates_and_does_not_destroy_last_successful_snapshot()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Inventory(Repo with { HeadSha = "head2" });
        _Git.BeforeClone = _ => throw new OperationCanceledException();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.RefreshAsync(TestContext.Current.CancellationToken));
        using var lease = cache.Acquire("org", "current", "repo");
        Assert.Equal("head1", lease!.Info.CommitSha);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.RefreshAsync(cancelled.Token));
    }

    [Fact]
    public async Task Cleanup_failure_does_not_undo_successful_update()
    {
        Inventory(Repo);
        var cache = Cache();
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        _Fs.ThrowOnDeleteDirectory = new IOException();
        Inventory(Repo with { HeadSha = "head2" });
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        Assert.Equal("head2", Assert.Single(cache.List("org", "current")).CommitSha);
    }

    public void Dispose()
    {
        if (Directory.Exists(_Root)) Directory.Delete(_Root, true);
    }
}

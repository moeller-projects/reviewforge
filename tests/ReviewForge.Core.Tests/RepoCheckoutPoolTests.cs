using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class RepoCheckoutPoolTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-pool-" + Guid.NewGuid().ToString("N"));

    public RepoCheckoutPoolTests() => Directory.CreateDirectory(_Root);

    public void Dispose()
    {
        if (Directory.Exists(_Root))
        {
            Directory.Delete(_Root, recursive: true);
        }
    }

    private RepoCheckoutPool Pool(TestGitOps git, string? pat = null)
        => new(git, new FakeWorkspaceFs(), _Root, pat);

    [Fact]
    public void Sanitizes_path_components_without_separator_collisions()
    {
        Assert.Equal("repo_id", RepoCheckoutPool.Sanitize("repo/id"));
        Assert.Equal("repo-id", RepoCheckoutPool.Sanitize("repo-id"));
        Assert.Equal("repo_id", RepoCheckoutPool.Sanitize("repo\\id"));
        Assert.NotEqual(RepoCheckoutPool.CheckoutKey("a/b", "head"), RepoCheckoutPool.CheckoutKey("a_b", "head"));
    }

    [Fact]
    public async Task Checkout_acquisition_metrics_classify_fresh_reused_private_failed_and_cancelled_results()
    {
        var samples = new ConcurrentQueue<AcquisitionSample>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Name == "reviewforge.checkout.acquire_ms")
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, state) =>
        {
            string? kind = null;
            string? result = null;
            bool? reused = null;
            bool? warmed = null;
            foreach (var tag in tags)
            {
                if (tag.Key == ReviewForgeTelemetry.TagKind) kind = tag.Value?.ToString();
                else if (tag.Key == ReviewForgeTelemetry.TagResult) result = tag.Value?.ToString();
                else if (tag.Key == ReviewForgeTelemetry.TagReused && bool.TryParse(tag.Value?.ToString(), out var reusedValue))
                    reused = reusedValue;
                else if (tag.Key == ReviewForgeTelemetry.TagWarmed && bool.TryParse(tag.Value?.ToString(), out var warmedValue))
                    warmed = warmedValue;
            }

            samples.Enqueue(new(kind, result, reused, warmed));
        });
        listener.Start();

        var git = new TestGitOps { HeadSha = "head" };
        var pool = Pool(git);
        pool.MarkWarmed("repo", "head");
        using (await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None)) { }
        using (await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None)) { }
        using (await pool.AcquirePrivateAsync(Guid.NewGuid(), "repo", "url", "base", "private-head", CancellationToken.None)) { }

        var failedPool = new RepoCheckoutPool(
            new TestGitOps { ThrowOnClone = true }, new FakeWorkspaceFs(), Path.Combine(_Root, "failed"));
        await Assert.ThrowsAsync<IOException>(() => failedPool.AcquireAsync("repo", "url", "base", "failed-head", CancellationToken.None));
        await Assert.ThrowsAsync<IOException>(() => failedPool.AcquirePrivateAsync(Guid.NewGuid(), "repo", "url", "base", "failed-private", CancellationToken.None));

        using var held = await pool.AcquireAsync("cancel-repo", "url", "base", "cancel-head", CancellationToken.None);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.AcquireAsync("cancel-repo", "url", "base", "cancel-head", cancelled.Token));

        var recorded = samples.ToArray();
        Assert.Contains(recorded, sample => sample is { Kind: "pooled", Result: "success", Reused: false, Warmed: true });
        Assert.Contains(recorded, sample => sample is { Kind: "pooled", Result: "success", Reused: true });
        Assert.Contains(recorded, sample => sample is { Kind: "private", Result: "success" });
        Assert.Contains(recorded, sample => sample is { Kind: "pooled", Result: "failure", Reused: null });
        Assert.Contains(recorded, sample => sample is { Kind: "private", Result: "failure", Reused: null });
        Assert.Contains(recorded, sample => sample is { Kind: "pooled", Result: "cancelled", Reused: null });
        var reuseDenominator = recorded.Count(sample =>
            sample.Kind == "pooled" && sample.Result == "success" && sample.Reused is not null);
        Assert.True(reuseDenominator >= 2);
        Assert.DoesNotContain(recorded, sample =>
            (sample.Result is "failure" or "cancelled") && sample.Reused is not null);
    }

    private sealed record AcquisitionSample(string? Kind, string? Result, bool? Reused, bool? Warmed);

    [Fact]
    public async Task Acquire_returns_per_head_checkout_and_dispose_is_idempotent()
    {
        var git = new TestGitOps();
        var pool = Pool(git);

        var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.Equal(pool.CheckoutPath("repo", "head"), checkout.Path);
        Assert.True(Directory.Exists(checkout.Path));
        checkout.Dispose();
        checkout.Dispose();

        using var second = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.Equal(2, git.CheckoutCount);
    }

    [Fact]
    public async Task CheckoutDirectoryCount_counts_materialized_heads()
    {
        var pool = Pool(new TestGitOps());
        Assert.Equal(0, pool.CheckoutDirectoryCount()); // checkout root missing

        using var a = await pool.AcquireAsync("repo", "url", "base", "head1", CancellationToken.None);
        using var b = await pool.AcquireAsync("repo", "url", "base", "head2", CancellationToken.None);
        Assert.Equal(2, pool.CheckoutDirectoryCount());
    }

    [Fact]
    public async Task Mirror_warmup_is_attributed_to_the_next_checkout()
    {
        var git = new TestGitOps();
        var pool = Pool(git, "pat");

        Assert.False(pool.HasCheckout("repo", "head"));
        await pool.WarmupAsync("repo", "url", "base", "head", CancellationToken.None);
        pool.MarkWarmed("repo", "head");

        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);

        Assert.True(pool.HasCheckout("repo", "head"));
        Assert.Contains("warmup", git.Calls);
        Assert.Equal("pat", git.WarmupPat);
    }

    [Fact]
    public async Task Acquire_ensures_commits_before_checkout()
    {
        var git = new TestGitOps();
        var pool = Pool(git);

        using var checkout = await pool.AcquireAsync("repo", "url", "base-sha", "head-sha", CancellationToken.None);

        Assert.Equal([("base-sha", "head-sha")], git.EnsuredCommits);
        Assert.Equal(["clone", "ensure", "checkout"], git.Calls);
    }

    [Fact]
    public async Task AcquireAsync_CloneFails_DeletesPartialDirectory()
    {
        var git = new TestGitOps {FailCloneTimes = 2};
        var pool = Pool(git);

        await Assert.ThrowsAsync<IOException>(() => pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None));

        Assert.False(Directory.Exists(pool.CheckoutPath("repo", "head")), "partial checkout must be removed");
    }

    [Fact]
    public async Task AcquireAsync_CloneFailsOnce_ThenRetriesAndSucceeds()
    {
        var git = new TestGitOps {FailCloneTimes = 1};
        var pool = Pool(git);

        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);

        Assert.True(Directory.Exists(checkout.Path));
        Assert.Equal(2, git.Calls.Count(c => c == "clone")); // one failed + one retried
        Assert.Equal(1, git.CloneCount); // only the successful clone counts
    }

    [Fact]
    public async Task AcquireAsync_CloneFailsTwice_Throws_AndDirRemoved()
    {
        var git = new TestGitOps {FailCloneTimes = 2};
        var pool = Pool(git);

        var ex = await Assert.ThrowsAsync<IOException>(() => pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None));
        Assert.Equal("clone failed midline", ex.Message);
        Assert.False(Directory.Exists(pool.CheckoutPath("repo", "head")));

        // No lease leak: once the clone stops failing, the same head is acquirable.
        git.FailCloneTimes = 0;
        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.True(Directory.Exists(checkout.Path));
    }

    [Fact]
    public async Task AcquireAsync_EnsureCommitsFailsOnExistingCheckout_DoesNotDelete()
    {
        var git = new TestGitOps {HeadSha = "head", ThrowOnEnsure = true};
        var pool = Pool(git);
        var path = pool.CheckoutPath("repo", "head");
        Directory.CreateDirectory(Path.Combine(path, ".git")); // a pre-existing, valid checkout

        await Assert.ThrowsAsync<IOException>(() => pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None));

        Assert.True(Directory.Exists(path), "an existing checkout must never be deleted by a failed acquire");
        Assert.DoesNotContain("clone", git.Calls);
    }

    [Fact]
    public async Task AcquireAsync_CleanupFailure_OriginalExceptionPropagates()
    {
        var git = new TestGitOps {FailCloneTimes = 2};
        var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs
        {
            ThrowOnDeleteDirectory = new IOException("delete failed"),
        }, _Root);

        var ex = await Assert.ThrowsAsync<IOException>(() => pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None));

        Assert.Equal("clone failed midline", ex.Message); // the clone error, not the cleanup error
    }

    [Fact]
    public async Task Different_heads_materialize_concurrently()
    {
        var git = new TestGitOps {CloneBarrier = new Barrier(2)};
        var pool = Pool(git);

        // Use dedicated workers and coordinate at the clone boundary instead of relying on timing.
        var first = Task.Factory.StartNew(
            () => pool.AcquireAsync("repo", "url", "base", "head-a", CancellationToken.None),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        var second = Task.Factory.StartNew(
            () => pool.AcquireAsync("repo", "url", "base", "head-b", CancellationToken.None),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        using var a = await first;
        using var b = await second;

        Assert.Equal(2, git.CheckoutCount);
        Assert.True(git.MaxConcurrentClones > 1, "independent heads should clone concurrently, not serialize");
    }

    [Fact]
    public async Task Evict_removes_oldest_over_repo_cap()
    {
        var pool = Pool(new TestGitOps());
        var repoDir = Path.GetDirectoryName(pool.CheckoutPath("repo", "old"))!;
        var old = Path.Combine(repoDir, "old");
        var middle = Path.Combine(repoDir, "middle");
        var newest = Path.Combine(repoDir, "newest");
        foreach (var path in new[] {old, middle, newest})
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "file"), "data");
        }

        var now = DateTime.UtcNow;
        Directory.SetLastWriteTimeUtc(old, now.AddMinutes(-3));
        Directory.SetLastWriteTimeUtc(middle, now.AddMinutes(-2));
        Directory.SetLastWriteTimeUtc(newest, now.AddMinutes(-1));

        var report = pool.Evict(new CheckoutEvictionOptions {MaxCheckoutsPerRepo = 2}, TimeProvider.System);

        Assert.Equal(3, report.Scanned);
        Assert.Equal(1, report.Deleted);
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(middle));
        Assert.True(Directory.Exists(newest));
    }

    private static void CreateCheckout(string path, int size, DateTime lastWrite)
    {
        Directory.CreateDirectory(path);
        File.WriteAllBytes(Path.Combine(path, "blob"), new byte[size]);
        Directory.SetLastWriteTimeUtc(path, lastWrite);
    }

    [Fact]
    public void Evict_enforces_global_budget_cross_repo_lru()
    {
        var pool = Pool(new TestGitOps());
        const int oneMb = 1_000_000;
        var now = DateTime.UtcNow;

        var a1 = pool.CheckoutPath("a", "old1");
        var a2 = pool.CheckoutPath("a", "old2");
        var b1 = pool.CheckoutPath("b", "new1");
        var b2 = pool.CheckoutPath("b", "new2");
        CreateCheckout(a1, oneMb, now.AddMinutes(-3));
        CreateCheckout(a2, oneMb, now.AddMinutes(-2));
        CreateCheckout(b1, oneMb, now.AddMinutes(-1));
        CreateCheckout(b2, oneMb, now);

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = 3L * oneMb, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(1, report.Deleted);
        Assert.Equal(oneMb, report.BytesFreed);
        Assert.Equal(3L * oneMb, report.BytesRemaining);
        Assert.False(Directory.Exists(a1)); // oldest cross-repo evicted
        Assert.True(Directory.Exists(a2));
        Assert.True(Directory.Exists(b1));
        Assert.True(Directory.Exists(b2));
    }

    [Fact]
    public void Evict_budget_zero_disables_global_pass()
    {
        var pool = Pool(new TestGitOps());
        const int oneMb = 1_000_000;
        var a1 = pool.CheckoutPath("a", "old1");
        var a2 = pool.CheckoutPath("a", "old2");
        CreateCheckout(a1, oneMb, DateTime.UtcNow.AddMinutes(-2));
        CreateCheckout(a2, oneMb, DateTime.UtcNow);

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = 0, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(0, report.Deleted);
        Assert.True(Directory.Exists(a1));
        Assert.True(Directory.Exists(a2));
    }

    [Fact]
    public async Task Evict_budget_skips_in_use_checkouts()
    {
        var pool = Pool(new TestGitOps());
        const int oneMb = 1_000_000;

        var heldPath = pool.CheckoutPath("repo", "held");
        CreateCheckout(heldPath, oneMb, DateTime.UtcNow);
        using var held = await pool.AcquireAsync("repo", "url", "base", "held", CancellationToken.None);
        Directory.SetLastWriteTimeUtc(heldPath, DateTime.UtcNow.AddMinutes(-5)); // held is oldest after acquire

        var other = pool.CheckoutPath("repo", "other");
        CreateCheckout(other, oneMb, DateTime.UtcNow.AddMinutes(-1));

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = oneMb + oneMb / 2, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(1, report.SkippedInUse);
        Assert.True(Directory.Exists(heldPath)); // in-use survives the budget pass
        Assert.False(Directory.Exists(other)); // next-oldest evicted instead
    }

    [Fact]
    public async Task Evict_budget_reports_over_budget_when_all_excess_in_use()
    {
        var pool = Pool(new TestGitOps());
        const int oneMb = 1_000_000;

        var p1 = pool.CheckoutPath("repo", "h1");
        var p2 = pool.CheckoutPath("repo", "h2");
        CreateCheckout(p1, oneMb, DateTime.UtcNow.AddMinutes(-5));
        CreateCheckout(p2, oneMb, DateTime.UtcNow.AddMinutes(-1));
        using var lease1 = await pool.AcquireAsync("repo", "url", "base", "h1", CancellationToken.None);
        using var lease2 = await pool.AcquireAsync("repo", "url", "base", "h2", CancellationToken.None);

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = oneMb, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(0, report.Deleted);
        Assert.Equal(2, report.SkippedInUse);
        Assert.True(report.BytesRemaining > oneMb);
    }

    [Fact]
    public async Task Acquire_populates_size_cache_for_budget_eviction()
    {
        var pool = Pool(new TestGitOps());
        const int oneMb = 1_000_000;

        var path = pool.CheckoutPath("repo", "head");
        CreateCheckout(path, oneMb, DateTime.UtcNow);
        using (var held = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None))
        {
            Directory.SetLastWriteTimeUtc(held.Path, DateTime.UtcNow.AddMinutes(-5));
        }

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = oneMb / 2, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(1, report.Deleted);
        Assert.Equal(oneMb, report.BytesFreed);
    }

    [Fact]
    public async Task Acquire_tolerates_size_measurement_failure()
    {
        var pool = new RepoCheckoutPool(new TestGitOps(), new FakeWorkspaceFs
        {
            ThrowOnEnumerateFilesRecursive = new IOException("size failed"),
        }, _Root);

        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);

        Assert.True(Directory.Exists(checkout.Path));
    }

    [Fact]
    public void Evict_tolerates_size_failure_for_survivors()
    {
        var pool = new RepoCheckoutPool(new TestGitOps(), new FakeWorkspaceFs
        {
            ThrowOnEnumerateFilesRecursive = new IOException("size failed"),
        }, _Root);
        var path = pool.CheckoutPath("repo", "head");
        CreateCheckout(path, 1000, DateTime.UtcNow);

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = 100, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(0, report.Deleted); // size unknown (0), budget not exceeded
    }

    [Fact]
    public void Evict_reports_delete_failures_from_count_pass()
    {
        var pool = new RepoCheckoutPool(new TestGitOps(), new FakeWorkspaceFs
        {
            ThrowOnDeleteDirectory = new IOException("delete failed"),
        }, _Root);
        var path = pool.CheckoutPath("repo", "head");
        CreateCheckout(path, 1000, DateTime.UtcNow.AddDays(-10));

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxAge = TimeSpan.FromDays(1), MaxTotalBytes = 0},
            TimeProvider.System);

        Assert.Equal(1, report.Failed);
        Assert.Single(report.FailureDetails);
        Assert.True(report.BytesRemaining > 0);
    }

    [Fact]
    public void Evict_reports_delete_failures_from_budget_pass()
    {
        var pool = new RepoCheckoutPool(new TestGitOps(), new FakeWorkspaceFs
        {
            ThrowOnDeleteDirectory = new IOException("delete failed"),
        }, _Root);
        var path = pool.CheckoutPath("repo", "head");
        CreateCheckout(path, 1000, DateTime.UtcNow);

        var report = pool.Evict(
            new CheckoutEvictionOptions {MaxTotalBytes = 100, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30)},
            TimeProvider.System);

        Assert.Equal(1, report.Failed);
        Assert.Single(report.FailureDetails);
        Assert.True(report.BytesRemaining > 100); // delete failed, still over budget
    }

    [Fact]
    public async Task Acquire_reuse_does_not_walk_the_filesystem_for_sizes()
    {
        var fs = new CountingFs();
        var git = new TestGitOps {HeadSha = "head"};
        var pool = new RepoCheckoutPool(git, fs, _Root);

        using (await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None))
        {
        }

        var walksAfterMaterialize = fs.EnumerateFilesRecursiveCalls;
        Assert.True(walksAfterMaterialize >= 1); // one initial measurement at materialization

        using var second = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.Equal("head", await git.GetHeadShaAsync(second.Path, CancellationToken.None)); // reuse fast path
        Assert.Equal(walksAfterMaterialize, fs.EnumerateFilesRecursiveCalls); // reuse never re-walks
    }

    [Fact]
    public async Task Evict_refreshes_hour_stale_sizes()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 9, 25, 12, 0, 0, TimeSpan.Zero));
        var pool = new RepoCheckoutPool(new TestGitOps(), new FakeWorkspaceFs(), _Root, clock: clock);
        using (var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None))
        {
            File.WriteAllBytes(Path.Combine(checkout.Path, "growth.blob"), new byte[5 * 1024 * 1024]);
        }

        var options = new CheckoutEvictionOptions
        {
            MaxTotalBytes = 1024 * 1024, MaxCheckoutsPerRepo = 10, MaxAge = TimeSpan.FromDays(30),
        };

        // Fresh stamp (< 1 h): the cached materialization size (~0) is used, no eviction.
        var fresh = pool.Evict(options, clock);
        Assert.Equal(0, fresh.Deleted);
        Assert.True(Directory.Exists(pool.CheckoutPath("repo", "head")));

        // Past the refresh interval: the sweep re-measures, sees 5 MB > 1 MB, evicts.
        clock.Advance(TimeSpan.FromHours(2));
        var stale = pool.Evict(options, clock);
        Assert.Equal(1, stale.Deleted);
        Assert.False(Directory.Exists(pool.CheckoutPath("repo", "head")));
    }

    /// <summary>Counts recursive file walks so tests can prove the acquire path never sizes.</summary>
    private sealed class CountingFs : IWorkspaceFs
    {
        private readonly FakeWorkspaceFs _Inner = new();

        public int EnumerateFilesRecursiveCalls { get; private set; }

        public void CreateDirectory(string path) => _Inner.CreateDirectory(path);
        public bool DirectoryExists(string path) => _Inner.DirectoryExists(path);
        public IReadOnlyList<string> EnumerateDirectories(string path) => _Inner.EnumerateDirectories(path);
        public string[] EnumerateFileSystemEntries(string path) => _Inner.EnumerateFileSystemEntries(path);

        public string[] EnumerateFilesRecursive(string path)
        {
            EnumerateFilesRecursiveCalls++;
            return _Inner.EnumerateFilesRecursive(path);
        }

        public DateTime GetCreationTimeUtc(string path) => _Inner.GetCreationTimeUtc(path);

        public long GetFileLength(string path) => _Inner.GetFileLength(path);
        public DateTime GetLastWriteTimeUtc(string path) => _Inner.GetLastWriteTimeUtc(path);
        public void SetLastWriteTimeUtc(string path, DateTime timestamp) => _Inner.SetLastWriteTimeUtc(path, timestamp);

        public Task<IDisposable> AcquireExclusiveLockAsync(string path, CancellationToken ct)
            => _Inner.AcquireExclusiveLockAsync(path, ct);

        public IDisposable? TryAcquireExclusiveLock(string path) => _Inner.TryAcquireExclusiveLock(path);
        public void DeleteDirectory(string path, bool recursive) => _Inner.DeleteDirectory(path, recursive);
    }


    [Fact]
    public async Task Evict_skips_a_checkout_held_by_a_lease()
    {
        var git = new TestGitOps();
        var pool = Pool(git);
        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Directory.SetLastWriteTimeUtc(checkout.Path, DateTime.UtcNow.AddDays(-10));

        var report = pool.Evict(new CheckoutEvictionOptions {MaxAge = TimeSpan.FromDays(1)}, TimeProvider.System);

        Assert.Equal(1, report.SkippedInUse);
        Assert.True(Directory.Exists(checkout.Path));
    }

    [Fact]
    public async Task Reuses_checkout_when_HEAD_already_matches()
    {
        var git = new TestGitOps {HeadSha = "head"};
        var pool = Pool(git);
        using (await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None))
        {
        }

        using var second = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);

        Assert.Equal(1, git.CloneCount);
        Assert.Equal(1, git.CheckoutCount);
    }

    [Fact]
    public async Task Acquire_failure_releases_lock()
    {
        var git = new TestGitOps {ThrowOnClone = true};
        var pool = Pool(git);
        await Assert.ThrowsAsync<IOException>(() => pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None));

        // The failed acquire must not leave the keyed semaphore behind: the same pool and key
        // must be acquirable once the clone stops failing.
        git.ThrowOnClone = false;
        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.True(Directory.Exists(checkout.Path));
    }

    [Fact]
    public async Task Acquire_propagates_cancellation_during_clone()
    {
        var git = new TestGitOps {Delay = TimeSpan.FromSeconds(5)};
        var pool = Pool(git);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pool.AcquireAsync("repo", "url", "base", "head", cts.Token));

        // The cancelled acquire must release the keyed lock: a fresh acquire succeeds.
        git.Delay = TimeSpan.Zero;
        using var checkout = await pool.AcquireAsync("repo", "url", "base", "head", CancellationToken.None);
        Assert.True(Directory.Exists(checkout.Path));
    }

    [Fact]
    public void Evict_cleans_an_empty_repository_directory()
    {
        var pool = Pool(new TestGitOps());
        var repoDir = Path.GetDirectoryName(pool.CheckoutPath("repo", "head"))!;
        var checkout = pool.CheckoutPath("repo", "head");
        Directory.CreateDirectory(checkout);
        File.WriteAllText(Path.Combine(checkout, "file"), "data");
        pool.Evict(new CheckoutEvictionOptions {MaxCheckoutsPerRepo = 0}, TimeProvider.System);
        Assert.False(Directory.Exists(repoDir));
    }

    [Fact]
    public async Task Keyed_lock_pool_prunes_after_release_and_honors_cancellation()
    {
        var locks = new KeyedLockPool();
        using (await locks.AcquireAsync("one", CancellationToken.None))
        {
        }

        Assert.Equal(0, locks.Count);

        using var held = await locks.AcquireAsync("one", CancellationToken.None);
        Assert.Null(locks.TryAcquire("one"));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => locks.AcquireAsync("one", canceled.Token));
    }

    [Fact]
    public async Task Keyed_lock_pool_prunes_after_cancelled_waiter_and_release()
    {
        var locks = new KeyedLockPool();

        using var held = await locks.AcquireAsync("key", CancellationToken.None);

        // A second waiter queues for the same key and is cancelled while blocked behind the holder.
        using var cts = new CancellationTokenSource();
        var pending = locks.AcquireAsync("key", cts.Token);
        cts.Cancel();

        // The semaphore does not guarantee whether a blocked waiter observes cancellation or wins
        // the now-free slot on release; either path must still prune the key and leave the
        // semaphore reusable (no idle-entry leak, no premature disposal).
        held!.Dispose();

        KeyedLockPool.Lease? waiter = null;
        try
        {
            waiter = await pending;
        }
        catch (OperationCanceledException)
        {
        }

        waiter?.Dispose();

        Assert.Equal(0, locks.Count);
        using var again = await locks.AcquireAsync("key", CancellationToken.None);
        Assert.NotNull(again);
    }

    [Fact]
    public async Task AcquirePrivate_uses_run_scoped_path_and_disposal_deletes_it()
    {
        var pool = Pool(new TestGitOps());
        var runId = Guid.NewGuid();
        var checkout = await pool.AcquirePrivateAsync(
            runId, "repo", "url", "base", "head", CancellationToken.None);

        Assert.Equal(pool.PrivatePath(runId), checkout.Path);
        Assert.True(Directory.Exists(checkout.Path));
        Assert.True(Directory.Exists(Path.Combine(checkout.Path, ".git")));

        checkout.Dispose();

        Assert.False(Directory.Exists(checkout.Path));
    }

    [Fact]
    public async Task Startup_recovery_in_another_pool_cannot_delete_a_live_private_checkout()
    {
        var activePool = Pool(new TestGitOps());
        var recoveryPool = Pool(new TestGitOps());
        var checkout = await activePool.AcquirePrivateAsync(
            Guid.NewGuid(), "repo", "url", "base", "head", CancellationToken.None);

        Assert.Equal(0, recoveryPool.ReapOrphanedPrivateCheckouts());
        Assert.True(Directory.Exists(checkout.Path));

        checkout.Dispose();

        Assert.Equal(0, recoveryPool.ReapOrphanedPrivateCheckouts());
        Assert.False(Directory.Exists(checkout.Path));
    }


    [Fact]
    public async Task Private_disposal_delete_failure_is_nonfatal_and_sweep_reaps_the_orphan()
    {
        var fs = new FakeWorkspaceFs {ThrowOnDeleteDirectory = new IOException("locked")};
        var pool = new RepoCheckoutPool(
            new TestGitOps(), fs, _Root, logger: NullLogger<RepoCheckoutPool>.Instance);
        var checkout = await pool.AcquirePrivateAsync(
            Guid.NewGuid(), "repo", "url", "base", "head", CancellationToken.None);
        var path = checkout.Path;

        checkout.Dispose();

        Assert.True(Directory.Exists(path));
        fs.ThrowOnDeleteDirectory = null;
        Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        var report = pool.Evict(
            new CheckoutEvictionOptions {PrivateMaxAgeMinutes = 60}, TimeProvider.System);

        Assert.Equal(1, report.Deleted);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public async Task Private_eviction_requires_age_and_a_free_run_lock()
    {
        var now = DateTimeOffset.UtcNow;
        var pool = Pool(new TestGitOps());
        var oldRun = Guid.NewGuid();
        var youngRun = Guid.NewGuid();
        var oldPath = pool.PrivatePath(oldRun);
        var youngPath = pool.PrivatePath(youngRun);
        Directory.CreateDirectory(oldPath);
        Directory.CreateDirectory(youngPath);
        File.WriteAllText(Path.Combine(oldPath, "file"), "old");
        File.WriteAllText(Path.Combine(youngPath, "file"), "young");
        Directory.SetCreationTimeUtc(oldPath, now.AddHours(-2).UtcDateTime);
        Directory.SetCreationTimeUtc(youngPath, now.UtcDateTime);
        var live = await pool.AcquirePrivateAsync(
            Guid.NewGuid(), "repo", "url", "base", "head", CancellationToken.None);
        Directory.SetCreationTimeUtc(live.Path, now.AddHours(-2).UtcDateTime);

        var report = pool.Evict(
            new CheckoutEvictionOptions {PrivateMaxAgeMinutes = 60},
            new FakeTimeProvider(now));

        Assert.Equal(3, report.Scanned);
        Assert.Equal(1, report.Deleted);
        Assert.Equal(1, report.SkippedInUse);
        Assert.False(Directory.Exists(oldPath));
        Assert.True(Directory.Exists(youngPath));
        Assert.True(Directory.Exists(live.Path));
        live.Dispose();
    }

    [Fact]
    public void Startup_recovery_deletes_orphaned_private_checkouts()
    {
        var pool = Pool(new TestGitOps());
        var orphan = pool.PrivatePath(Guid.NewGuid());
        Directory.CreateDirectory(orphan);
        File.WriteAllText(Path.Combine(orphan, "file"), "orphan");

        var deleted = pool.ReapOrphanedPrivateCheckouts();

        Assert.Equal(1, deleted);
        Assert.False(Directory.Exists(orphan));
    }

    [Fact]
    public void Evict_private_pass_runs_without_pooled_root_and_disabled_sweep_does_nothing()
    {
        var pool = Pool(new TestGitOps());
        var path = pool.PrivatePath(Guid.NewGuid());
        CreateCheckout(path, 17, DateTime.UtcNow);
        Directory.SetCreationTimeUtc(path, DateTime.UtcNow.AddHours(-2));
        Directory.Delete(Path.Combine(_Root, "checkouts"), recursive: true);

        var disabled = pool.Evict(new CheckoutEvictionOptions {Enabled = false}, TimeProvider.System);
        Assert.Equal((0, 0, 0, 0L, 0L, 0),
            (disabled.Scanned, disabled.Deleted, disabled.SkippedInUse, disabled.BytesFreed, disabled.BytesRemaining, disabled.Failed));
        Assert.Empty(disabled.FailureDetails);
        Assert.True(Directory.Exists(path));

        var report = pool.Evict(new CheckoutEvictionOptions(), TimeProvider.System);
        Assert.Equal(1, report.Scanned);
        Assert.Equal(1, report.Deleted);
        Assert.Equal(17, report.BytesFreed);
        Assert.Equal(0, report.BytesRemaining);
        Assert.Equal(0, report.SkippedInUse);
        Assert.Equal(0, report.Failed);
        Assert.Empty(report.FailureDetails);
        Assert.False(Directory.Exists(path));
    }

    [Fact]
    public void Evict_failure_details_follow_private_then_pooled_then_budget_order_without_retrying_failed_survivors()
    {
        var fs = new FakeWorkspaceFs {ThrowOnDeleteDirectory = new UnauthorizedAccessException("locked")};
        var pool = new RepoCheckoutPool(new TestGitOps(), fs, _Root);
        var privatePath = pool.PrivatePath(Guid.NewGuid());
        var stale = pool.CheckoutPath("repo", "stale");
        var fresh = pool.CheckoutPath("repo", "fresh");
        CreateCheckout(privatePath, 7, DateTime.UtcNow);
        Directory.SetCreationTimeUtc(privatePath, DateTime.UtcNow.AddHours(-2));
        CreateCheckout(stale, 11, DateTime.UtcNow.AddDays(-10));
        CreateCheckout(fresh, 13, DateTime.UtcNow);
        var options = new CheckoutEvictionOptions {MaxAge = TimeSpan.FromDays(1), MaxTotalBytes = 1};

        var report = pool.Evict(options, TimeProvider.System);

        Assert.Equal(3, report.Scanned);
        Assert.Equal(0, report.Deleted);
        Assert.Equal(0, report.SkippedInUse);
        Assert.Equal(0, report.BytesFreed);
        Assert.Equal(24, report.BytesRemaining); // private bytes are outside the pooled budget
        Assert.Equal(3, report.Failed);
        Assert.Equal(new[] {privatePath, stale, fresh}.Select(path => $"{path}: UnauthorizedAccessException"), report.FailureDetails);

        // The next invocation starts fresh and can reacquire every lease after failures.
        fs.ThrowOnDeleteDirectory = null;
        var retry = pool.Evict(options, TimeProvider.System);
        Assert.Equal(3, retry.Deleted);
        Assert.Equal(31, retry.BytesFreed);
        Assert.Equal(0, retry.BytesRemaining);
        Assert.Equal(0, retry.Failed);
        Assert.Empty(retry.FailureDetails);
        Assert.True(Directory.Exists(Path.GetDirectoryName(stale)!)); // budget deletion does not repeat repository cleanup
    }

    [Fact]
    public void Evict_measurement_failure_keeps_pooled_candidate_and_reports_private_failure_without_pooled_root()
    {
        var fs = new FakeWorkspaceFs {ThrowOnEnumerateFilesRecursive = new IOException("size failed")};
        var pool = new RepoCheckoutPool(new TestGitOps(), fs, _Root);
        var path = pool.CheckoutPath("repo", "head");
        CreateCheckout(path, 11, DateTime.UtcNow.AddDays(-10));
        var options = new CheckoutEvictionOptions {MaxAge = TimeSpan.FromDays(1), MaxTotalBytes = 1};

        var pooled = pool.Evict(options, TimeProvider.System);
        Assert.Equal(1, pooled.Scanned);
        Assert.Equal(1, pooled.Failed);
        Assert.Equal(0, pooled.Deleted);
        Assert.Equal(0, pooled.BytesRemaining);
        Assert.Equal(new[] {$"{path}: IOException"}, pooled.FailureDetails);
        Assert.True(Directory.Exists(path));

        Directory.Delete(Path.Combine(_Root, "checkouts"), recursive: true);
        var privatePath = pool.PrivatePath(Guid.NewGuid());
        CreateCheckout(privatePath, 7, DateTime.UtcNow);
        Directory.SetCreationTimeUtc(privatePath, DateTime.UtcNow.AddHours(-2));
        var privateReport = pool.Evict(options, TimeProvider.System);
        Assert.Equal(1, privateReport.Scanned);
        Assert.Equal(1, privateReport.Failed);
        Assert.Equal(0, privateReport.Deleted);
        Assert.Equal(0, privateReport.BytesFreed);
        Assert.Equal(0, privateReport.BytesRemaining);
        Assert.Equal(new[] {$"{privatePath}: IOException"}, privateReport.FailureDetails);
        Assert.True(Directory.Exists(privatePath));
    }

    [Fact]
    public void Evict_returns_empty_when_disabled_or_checkout_root_missing()
    {
        var pool = Pool(new TestGitOps());
        Assert.Equal(0, pool.Evict(new CheckoutEvictionOptions {Enabled = false}, TimeProvider.System).Scanned);

        Directory.Delete(Path.Combine(_Root, "checkouts"), recursive: true);
        Assert.Equal(0, pool.Evict(new CheckoutEvictionOptions(), TimeProvider.System).Scanned);
    }

    private sealed class TestGitOps : IGitOps
    {
        private readonly object _Gate = new();
        private int _ActiveClones;
        private int _MaxConcurrentClones;
        public Barrier? CloneBarrier { get; init; }
        public TimeSpan Delay { get; set; }
        public bool ThrowOnClone { get; set; }

        /// <summary>Consecutive CloneOrOpen calls that throw after leaving a partial .git dir.</summary>
        public int FailCloneTimes { get; set; }

        public bool ThrowOnEnsure { get; set; }
        public int CheckoutCount { get; private set; }
        public int CloneCount { get; private set; }
        public string? WarmupPat { get; private set; }
        public int MaxConcurrentClones => Volatile.Read(ref _MaxConcurrentClones);
        public string? HeadSha { get; init; }
        public List<(string Base, string Head)> EnsuredCommits { get; } = [];
        public List<string> Calls { get; } = [];

        public async Task<string> CloneOrOpenAsync(string cloneUrl, string workDir, string? pat, CancellationToken ct, string? mirrorPath = null)
        {
            lock (_Gate)
            {
                Calls.Add("clone");
            }

            if (ThrowOnClone)
            {
                throw new IOException("clone failed");
            }

            if (FailCloneTimes > 0)
            {
                FailCloneTimes--;
                // Simulates a mid-clone failure: a partial checkout is left on disk.
                Directory.CreateDirectory(Path.Combine(workDir, ".git"));
                throw new IOException("clone failed midline");
            }

            var active = Interlocked.Increment(ref _ActiveClones);
            while (true)
            {
                var observed = Volatile.Read(ref _MaxConcurrentClones);
                if (active <= observed || Interlocked.CompareExchange(ref _MaxConcurrentClones, active, observed) == observed)
                {
                    break;
                }
            }

            lock (_Gate)
            {
                CloneCount++;
            }

            try
            {
                if (CloneBarrier is not null && !CloneBarrier.SignalAndWait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("clone operations did not overlap");
                }

                if (Delay > TimeSpan.Zero)
                {
                    await Task.Delay(Delay, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Decrement(ref _ActiveClones);
            }

            Directory.CreateDirectory(Path.Combine(workDir, ".git"));
            return workDir;
        }

        public Task CheckoutAsync(string repoPath, string commitSha, CancellationToken ct)
        {
            lock (_Gate)
            {
                Calls.Add("checkout");
                CheckoutCount++;
            }

            return Task.CompletedTask;
        }

        public Task<string?> GetHeadShaAsync(string repoPath, CancellationToken ct) => Task.FromResult(HeadSha);

        public Task EnsureCommitsAsync(string repoPath, string cloneUrl, string baseSha, string headSha, string? pat, CancellationToken ct)
        {
            lock (_Gate)
            {
                Calls.Add("ensure");
                EnsuredCommits.Add((baseSha, headSha));
            }

            return ThrowOnEnsure
                ? Task.FromException(new IOException("ensure failed"))
                : Task.CompletedTask;
        }

        public Task<string> GetDiffAsync(string repoPath, string baseSha, string headSha, CancellationToken ct, DiffBudget? budget = null) => Task.FromResult(string.Empty);

        public Task<string> GetMergeBaseShaAsync(string repoPath, string firstSha, string secondSha, CancellationToken ct)
            => Task.FromResult("fake-merge-base");

        public Task WarmupMirrorAsync(string mirrorPath, string cloneUrl, string baseSha, string headSha, string? pat, CancellationToken ct)
        {
            lock (_Gate)
            {
                Calls.Add("warmup");
                EnsuredCommits.Add((baseSha, headSha));
                WarmupPat = pat;
            }

            return ThrowOnEnsure
                ? Task.FromException(new IOException("warmup failed"))
                : Task.CompletedTask;
        }

        public Task<string> CommitAsync(
            string repoPath, string message, string authorName, string authorEmail,
            IReadOnlyList<string>? paths, CancellationToken ct)
            => Task.FromResult("test-sha");

        public Task PushAsync(
            string repoPath, string cloneUrl, string remoteBranch, string expectedRemoteTipSha, string? pat, CancellationToken ct)
            => Task.CompletedTask;

        public Task<string?> GetRemoteTipAsync(
            string repoPath, string cloneUrl, string remoteBranch, string? pat, CancellationToken ct)
            => Task.FromResult<string?>(null);

        public Task<IReadOnlySet<string>> GetCommitsOnRemoteBranchAsync(
            string repoPath, string cloneUrl, string remoteBranch, IReadOnlyCollection<string> commitShas,
            string? pat, CancellationToken ct)
            => throw new NotSupportedException("Checkout-pool tests do not reconcile pushes.");

    }
}

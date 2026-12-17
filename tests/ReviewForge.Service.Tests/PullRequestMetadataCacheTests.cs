using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class PullRequestMetadataCacheTests
{
    private static readonly PrKey Key = new("org", "project", "repo", 42);
    private static PullRequestMetadata Metadata(PrKey key, PullRequestState state = PullRequestState.Completed)
        => new(key, "Historical title", "Repository", "https://example.com/pr", "head", state);

    [Fact]
    public async Task Shares_inflight_reads_without_cancelling_other_waiters_and_refreshes_reopened_prs_after_ttl()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken fetchToken = default;
        var source = new FakePullRequestSource();
        source.PullRequestMetadata[Key] = Metadata(Key, PullRequestState.Abandoned);
        source.BeforeGetPullRequestMetadata = async (_, token) => { fetchToken = token; entered.TrySetResult(); await release.Task.WaitAsync(token); };
        var clock = new FakeTimeProvider();
        using var cache = new DashboardInventoryCache(source, clock);
        using var cancelled = new CancellationTokenSource();
        var first = cache.GetPullRequestMetadataAsync(Key, cancelled.Token);
        var second = cache.GetPullRequestMetadataAsync(Key, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        Assert.False(fetchToken.IsCancellationRequested);
        release.SetResult();
        var result = await second;
        Assert.Equal(PullRequestState.Abandoned, result.Metadata!.State);
        Assert.Same(result, await cache.GetPullRequestMetadataAsync(Key, ct));
        Assert.Equal(1, source.PullRequestMetadataFetches);
        source.PullRequestMetadata[Key] = Metadata(Key, PullRequestState.Active);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(PullRequestState.Active, (await cache.GetPullRequestMetadataAsync(Key, ct)).Metadata!.State);
        Assert.Equal(2, source.PullRequestMetadataFetches);
    }

    [Fact]
    public async Task Failures_are_content_free_cached_briefly_and_can_recover()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource { ThrowOnGetPullRequestMetadata = new InvalidOperationException("private PAT and path") };
        var clock = new FakeTimeProvider();
        using var cache = new DashboardInventoryCache(source, clock);
        var failed = await cache.GetPullRequestMetadataAsync(Key, ct);
        Assert.Null(failed.Metadata);
        Assert.NotNull(failed.Warning);
        Assert.DoesNotContain("private", failed.Warning);
        Assert.Same(failed, await cache.GetPullRequestMetadataAsync(Key, ct));
        Assert.Equal(1, source.PullRequestMetadataFetches);
        source.ThrowOnGetPullRequestMetadata = null;
        source.PullRequestMetadata[Key] = Metadata(Key);
        clock.Advance(TimeSpan.FromSeconds(31));
        var recovered = await cache.GetPullRequestMetadataAsync(Key, ct);
        Assert.Equal(PullRequestState.Completed, recovered.Metadata!.State);
        Assert.Null(recovered.Warning);
    }

    [Fact]
    public async Task Wrong_full_identity_is_not_accepted_as_evidence_of_closure_and_unknown_state_remains_explicit()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource();
        source.PullRequestMetadata[Key] = Metadata(Key with { Org = "other" });
        var clock = new FakeTimeProvider();
        using var cache = new DashboardInventoryCache(source, clock);
        var wrong = await cache.GetPullRequestMetadataAsync(Key, ct);
        Assert.Null(wrong.Metadata);
        Assert.NotNull(wrong.Warning);
        source.PullRequestMetadata[Key] = Metadata(Key, PullRequestState.Unknown);
        clock.Advance(TimeSpan.FromSeconds(31));
        var unknown = await cache.GetPullRequestMetadataAsync(Key, ct);
        Assert.Equal("Historical title", unknown.Metadata!.Title);
        Assert.Equal(PullRequestState.Unknown, unknown.Metadata.State);
        Assert.NotNull(unknown.Warning);
    }

    [Fact]
    public async Task Lookup_timeout_bounds_even_a_source_ignoring_cancellation_and_late_results_do_not_replace_unknown()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken fetchToken = default;
        var source = new FakePullRequestSource();
        source.PullRequestMetadata[Key] = Metadata(Key);
        source.BeforeGetPullRequestMetadata = async (_, token) => { fetchToken = token; entered.TrySetResult(); await release.Task; };
        var clock = new FakeTimeProvider();
        using var cache = new DashboardInventoryCache(source, clock);
        var read = cache.GetPullRequestMetadataAsync(Key, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        clock.Advance(DashboardInventoryCache.MetadataTimeout);
        var result = await read;
        Assert.Null(result.Metadata);
        Assert.NotNull(result.Warning);
        Assert.True(fetchToken.IsCancellationRequested);
        release.SetResult();
        Assert.Same(result, await cache.GetPullRequestMetadataAsync(Key, ct));
    }

    [Fact]
    public async Task Metadata_source_concurrency_is_bounded_across_different_prs()
    {
        var ct = TestContext.Current.CancellationToken;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new object();
        var active = 0;
        var max = 0;
        var source = new FakePullRequestSource();
        source.BeforeGetPullRequestMetadata = async (_, token) =>
        {
            lock (gate) { max = Math.Max(max, ++active); if (active == 4) entered.TrySetResult(); }
            await release.Task.WaitAsync(token);
            lock (gate) active--;
        };
        using var cache = new DashboardInventoryCache(source, TimeProvider.System);
        var reads = Enumerable.Range(1, 8).Select(id => cache.GetPullRequestMetadataAsync(Key with { PrId = id }, ct)).ToArray();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(4, source.PullRequestMetadataFetches);
        release.SetResult();
        await Task.WhenAll(reads);
        Assert.Equal(4, max);
        Assert.Equal(8, source.PullRequestMetadataFetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cache_capacity_evicts_completed_entries_but_never_discards_inflight_reads(bool inflight)
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakePullRequestSource();
        if (inflight) source.BeforeGetPullRequestMetadata = (_, token) => release.Task.WaitAsync(token);
        using var cache = new DashboardInventoryCache(source, TimeProvider.System);
        var reads = Enumerable.Range(1, DashboardInventoryCache.MetadataCapacity)
            .Select(id => cache.GetPullRequestMetadataAsync(Key with { PrId = id }, ct)).ToArray();
        if (!inflight) await Task.WhenAll(reads);
        var overflow = cache.GetPullRequestMetadataAsync(Key with { PrId = DashboardInventoryCache.MetadataCapacity + 1 }, ct);
        Assert.True(overflow.IsCompletedSuccessfully);
        Assert.Null((await overflow).Metadata);
        if (inflight) Assert.Contains("capacity", (await overflow).Warning);
        release.SetResult();
        await Task.WhenAll(reads);
        var before = source.PullRequestMetadataFetches;
        await cache.GetPullRequestMetadataAsync(Key with { PrId = 1 }, ct);
        Assert.Equal(inflight ? before : before + 1, source.PullRequestMetadataFetches);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_stop_and_disposal_cancel_fetches_and_precancelled_callers_do_not_start_them(bool hostStop)
    {
        var ct = TestContext.Current.CancellationToken;
        using var host = Host.CreateApplicationBuilder().Build();
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken fetchToken = default;
        var source = new FakePullRequestSource();
        source.BeforeGetPullRequestMetadata = async (_, token) => { fetchToken = token; entered.TrySetResult(); await Task.Delay(Timeout.Infinite, token); };
        using var cache = new DashboardInventoryCache(source, TimeProvider.System, lifetime);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cache.GetPullRequestMetadataAsync(Key, cancelled.Token));
        Assert.Equal(0, source.PullRequestMetadataFetches);
        var read = cache.GetPullRequestMetadataAsync(Key, ct);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        if (hostStop) lifetime.StopApplication(); else cache.Dispose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(fetchToken.IsCancellationRequested);
        if (!hostStop) Assert.Throws<ObjectDisposedException>(() => { _ = cache.GetPullRequestMetadataAsync(Key, ct); });
    }
}

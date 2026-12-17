using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ClosedPullRequestWorklistTests
{
    private static readonly PrKey Key = new("org", "project", "repo", 42);
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static PullRequestMetadata Metadata(PrKey key, PullRequestState state) => new(key,
        "A named historical PR", "Repository", "https://example.com/pr", "head", state);
    private static ReviewRun Draft(PrKey key, DateTimeOffset at) => new(Guid.NewGuid(), key, "head", ReviewKind.Full,
        at, at.AddMinutes(1), true, [new("key", "rule", "warning", "Title", "a.cs", 1, null, FindingJson: "{}")], Pipeline: "ReviewDraft");

    [Theory]
    [InlineData(PullRequestState.Completed)]
    [InlineData(PullRequestState.Abandoned)]
    public async Task Confirmed_closed_pr_never_needs_attention_but_retains_named_history_and_active_run_status(PullRequestState state)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource();
        source.PullRequestMetadata[Key] = Metadata(Key, state);
        using var cache = new DashboardInventoryCache(source, TimeProvider.System);
        var store = new FakeFindingStore();
        var draft = Draft(Key, Now);
        await store.SaveRunAsync(draft, ct);
        await store.SaveRunAsync(draft with { Id = Guid.NewGuid(), StartedAt = Now.AddHours(1), Success = false, Findings = [] }, ct);
        await store.SaveRunAsync(draft with { Id = Guid.NewGuid(), StartedAt = Now.AddHours(2), CompletedAt = null }, ct);
        var queue = new InMemoryReviewQueue();
        Assert.True(queue.TryEnqueue(new(Guid.NewGuid(), Key, Now.AddHours(3), HeadSha: "head")).Accepted);
        var running = new ReviewRequest(Guid.NewGuid(), Key, Now.AddHours(4), HeadSha: "head");
        var tracker = new RunTracker();
        tracker.Register(running);
        tracker.Set(running.RunId, Key, RunState.Running);
        var service = new RunWorklistQueryService(cache, tracker, queue, new InFlightClaims(), store, TimeProvider.System);

        var attention = await service.GetAsync(0, 100, null, true, ct);
        Assert.Empty(attention.Items);
        Assert.False(attention.HasMore);
        var all = await service.GetAsync(0, 100, null, false, ct);
        Assert.Equal(5, all.Items.Count);
        Assert.All(all.Items, item =>
        {
            Assert.False(item.NeedsAttention);
            Assert.Equal(state, item.PullRequestState);
            Assert.Equal("A named historical PR", item.Title);
            Assert.Equal("Repository", item.RepositoryName);
            Assert.Equal("https://example.com/pr", item.BrowserUrl);
        });
        Assert.Contains(all.Items, i => i.Run.State == RunState.Running);
        Assert.Contains(all.Items, i => i.Run.State == RunState.Queued);
        Assert.Contains(all.Items, i => i.Run.IsIncomplete);
        Assert.Equal(1, source.PullRequestMetadataFetches);
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Replies);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closed_filter_precedes_pagination_and_scans_beyond_a_durable_page(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(Path.GetTempPath(), $"closed-worklist-{Guid.NewGuid():N}.db");
        var connection = $"Data Source={path};Pooling=False";
        try
        {
            var source = new FakePullRequestSource();
            source.PullRequestMetadata[Key] = Metadata(Key, PullRequestState.Completed);
            var activeKey = Key with { PrId = 43 };
            source.PullRequestMetadata[activeKey] = Metadata(activeKey, PullRequestState.Active);
            using var cache = new DashboardInventoryCache(source, TimeProvider.System);
            if (sqlite) await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
            var older = Draft(activeKey, Now);
            var newer = Draft(activeKey, Now.AddMinutes(2));
            await store.SaveRunAsync(older, ct);
            await store.SaveRunAsync(newer, ct);
            for (var i = 0; i < 105; i++) await store.SaveRunAsync(Draft(Key, Now.AddMinutes(i + 10)), ct);
            var service = new RunWorklistQueryService(cache, new RunTracker(), new InMemoryReviewQueue(), new InFlightClaims(), (IRunHistoryStore)store, TimeProvider.System);

            var first = await service.GetAsync(0, 1, null, true, ct);
            Assert.Equal(newer.Id, Assert.Single(first.Items).Run.RunId);
            Assert.True(first.HasMore);
            var second = await service.GetAsync(1, 1, null, true, ct);
            Assert.Equal(older.Id, Assert.Single(second.Items).Run.RunId);
            Assert.False(second.HasMore);
            var history = await service.GetAsync(0, 100, null, false, ct);
            Assert.Equal(100, history.Items.Count);
            Assert.All(history.Items, item => Assert.Equal(PullRequestState.Completed, item.PullRequestState));
            Assert.Equal(2, source.PullRequestMetadataFetches);
        }
        finally { foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(path + suffix); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_inaccessible_metadata_is_unknown_not_closed_even_with_a_complete_empty_inventory(bool inaccessible)
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource();
        if (inaccessible) source.ThrowOnGetPullRequestMetadata = new InvalidOperationException("private PAT and provider path");
        using var cache = new DashboardInventoryCache(source, TimeProvider.System);
        var store = new FakeFindingStore();
        await store.SaveRunAsync(Draft(Key, Now), ct);
        var response = await new RunWorklistQueryService(cache, new RunTracker(), new InMemoryReviewQueue(), new InFlightClaims(), store, TimeProvider.System)
            .GetAsync(0, 100, null, true, ct);

        var item = Assert.Single(response.Items);
        Assert.Equal(PullRequestState.Unknown, item.PullRequestState);
        Assert.True(item.NeedsAttention);
        Assert.Null(item.Title);
        Assert.NotEmpty(response.SourceWarnings);
        Assert.DoesNotContain("private", string.Join(" ", response.SourceWarnings));
    }

    [Fact]
    public async Task Lookup_budget_spans_durable_pages_and_preserves_unchecked_prs_as_unknown()
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = new FakeTimeProvider();
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        for (var id = 1; id <= 101; id++)
        {
            var key = Key with { PrId = id };
            source.PullRequestMetadata[key] = Metadata(key, PullRequestState.Completed);
            await store.SaveRunAsync(Draft(key, Now.AddMinutes(id)), ct);
        }
        source.BeforeGetPullRequestMetadata = (key, _) =>
        {
            if (key.PrId == 101) clock.Advance(DashboardInventoryCache.MetadataTimeout);
            return Task.CompletedTask;
        };
        using var cache = new DashboardInventoryCache(source, clock);
        var service = new RunWorklistQueryService(cache, new RunTracker(), new InMemoryReviewQueue(), new InFlightClaims(), store, clock);
        var response = await service.GetAsync(0, 100, null, true, ct);
        Assert.Equal(new[] { 101, 1 }, response.Items.Select(i => i.Pr.PrId));
        Assert.All(response.Items, item => Assert.Equal(PullRequestState.Unknown, item.PullRequestState));
        Assert.Contains(response.SourceWarnings, warning => warning.Contains("budget", StringComparison.Ordinal));
        Assert.Equal(100, source.PullRequestMetadataFetches);
        Assert.False(response.HasMore);
    }

    [Fact]
    public async Task Closed_metadata_is_scoped_by_full_identity_and_open_inventory_needs_no_lookup()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new FakePullRequestSource();
        source.PullRequestMetadata[Key] = Metadata(Key, PullRequestState.Abandoned);
        var open = Key with { RepositoryId = "open-repo" };
        source.Inventory = new([new(new(open, source.Pr with { SourceCommitSha = "head" }, "main", "creator", "Creator"), "Open repo", "https://example.com/open")], true, []);
        using var cache = new DashboardInventoryCache(source, TimeProvider.System);
        var store = new FakeFindingStore();
        foreach (var key in new[] { Key, open, Key with { Org = "other" }, Key with { Project = "other" } })
            await store.SaveRunAsync(Draft(key, Now), ct);
        var response = await new RunWorklistQueryService(cache, new RunTracker(), new InMemoryReviewQueue(), new InFlightClaims(), store, TimeProvider.System)
            .GetAsync(0, 100, null, true, ct);

        Assert.Equal(3, response.Items.Count);
        Assert.DoesNotContain(response.Items, i => i.Pr == Key);
        Assert.Equal(PullRequestState.Active, response.Items.Single(i => i.Pr == open).PullRequestState);
        Assert.All(response.Items.Where(i => i.Pr != open), i => Assert.Equal(PullRequestState.Unknown, i.PullRequestState));
        Assert.Equal(3, source.PullRequestMetadataFetches);
    }
}

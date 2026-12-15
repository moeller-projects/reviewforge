using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class CrossRepositoryAccessTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-ext-service-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Registration_is_opt_in_and_cache_is_isolated_from_checkout_eviction(bool enabled)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CrossRepository:Enabled"] = enabled.ToString(), ["Workspace:WorkDir"] = _Root,
            ["Ado:OrgUrl"] = "https://dev.azure.com/org", ["Ado:Project"] = "project",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddReviewForge(configuration);
        services.AddSingleton<IOrganizationRepositorySource>(new FakeOrganizationRepositorySource());
        services.AddSingleton<IGitOps>(new FakeGitOps());
        using var provider = services.BuildServiceProvider();
        Assert.Equal(enabled, provider.GetRequiredService<IOptions<CrossRepositoryOptions>>().Value.Enabled);
        var descriptor = services.Where(d => d.ServiceType == typeof(IHostedService))
            .SingleOrDefault(d => d.ImplementationType == typeof(ExternalRepositorySyncWorker));
        if (enabled)
        {
            Assert.NotNull(descriptor);
            Assert.Same(provider.GetRequiredService<ExternalRepositoryCache>(), provider.GetRequiredService<IExternalRepositoryCache>());
        }
        else
        {
            Assert.Null(descriptor);
            Assert.Null(provider.GetService<IExternalRepositoryCache>());
        }
    }

    [Fact]
    public async Task Worker_synchronizes_immediately_then_hourly_without_blocking_startup_and_stops_cleanly()
    {
        var source = new FakeOrganizationRepositorySource { Inventory = new([
            new("org", "project", "other", "Other", "https://example/other", "refs/heads/main", "head")], true) };
        var clock = new FakeTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var git = new FakeGitOps { BeforeClone = async ct => { entered.TrySetResult(); await release.Task.WaitAsync(ct); } };
        var cache = new ExternalRepositoryCache(source, git, new FakeWorkspaceFs(), _Root, clock: clock);
        using var worker = new ExternalRepositorySyncWorker(cache, clock, NullLogger<ExternalRepositorySyncWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal("syncing", Assert.Single(cache.List("org", "current")).State);
        release.SetResult();
        await WaitUntilAsync(() => source.Fetches >= 1 && cache.List("org", "current").Single().State == "ready");
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Equal(1, source.Fetches);
        clock.Advance(TimeSpan.FromMinutes(1));
        await WaitUntilAsync(() => source.Fetches >= 2);
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Unexpected_pass_failure_does_not_stop_future_refreshes()
    {
        var source = new FakeOrganizationRepositorySource { ThrowOnGetRepositories = new OperationCanceledException() };
        var clock = new FakeTimeProvider();
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        using var worker = new ExternalRepositorySyncWorker(cache, clock, NullLogger<ExternalRepositorySyncWorker>.Instance);
        await worker.StartAsync(TestContext.Current.CancellationToken);
        await WaitUntilAsync(() => source.Fetches == 1);
        source.ThrowOnGetRepositories = null;
        clock.Advance(TimeSpan.FromHours(1));
        await WaitUntilAsync(() => source.Fetches >= 2);
        await worker.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(worker.ExecuteTask!.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Factory_binds_external_tools_to_each_requests_repository_and_omits_them_without_identity()
    {
        var source = new FakeOrganizationRepositorySource { Inventory = new([
            new("org", "project", "other", "Other", "https://example/other", "refs/heads/main", "head")], true) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), _Root);
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("done"), ScriptedChatClient.Text("done"));
        var factory = new AgentFactory(new FakeChatClientFactory(chat), Options.Create(new ReviewOptions()), NullLoggerFactory.Instance, cache);
        await factory.Create(new PrKey("org", "project", "other", 1)).RunAsync(
            new("review", new(), new(), _Root, ToolProfile.Review), TestContext.Current.CancellationToken);
        Assert.Contains(chat.ReceivedOptions[0]!.Tools!.OfType<AIFunction>(), t => t.Name == "external_repo_list");
        await factory.Create().RunAsync(new("review", new(), new(), _Root, ToolProfile.Review), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(chat.ReceivedOptions[1]!.Tools!.OfType<AIFunction>(), t => t.Name.StartsWith("external_repo_", StringComparison.Ordinal));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        while (!condition()) await Task.Delay(1, timeout.Token);
    }

    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
}

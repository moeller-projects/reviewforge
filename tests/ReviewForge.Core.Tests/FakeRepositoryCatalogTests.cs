using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FakeRepositoryCatalogTests
{
    [Fact]
    public async Task Returns_configured_repositories_and_partial_status()
    {
        var fake = new FakeRepositoryCatalog
        {
            Repositories = [new RepositoryInfo("org", "project-id", "project", "repo-id", "repo", null, "https://clone", null, false)],
            Complete = false,
            Warnings = ["partial"]
        };
        var result = await fake.ListRepositoriesAsync(TestContext.Current.CancellationToken);
        Assert.Equal(fake.Repositories, result.Repositories);
        Assert.False(result.Complete);
        Assert.Equal(fake.Warnings, result.Warnings);
        Assert.Null(Assert.Single(result.Repositories).SizeBytes);
        fake.Complete = true;
        fake.Warnings = [];
        result = await fake.ListRepositoriesAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Complete);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Failure_and_cancellation_propagate()
    {
        var error = new InvalidOperationException("failed");
        var fake = new FakeRepositoryCatalog { ThrowOnList = error };
        Assert.Same(error, await Assert.ThrowsAsync<InvalidOperationException>(
            () => fake.ListRepositoriesAsync(TestContext.Current.CancellationToken)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fake.ListRepositoriesAsync(cts.Token));
    }
}

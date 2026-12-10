using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using ReviewForge.Infrastructure.Ado;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class AdoRepositoryCatalogReaderTests
{
    private static TeamProjectReference Project(string name = "project") => new() { Id = Guid.NewGuid(), Name = name };
    private static GitRepository Repository() => new()
    {
        Id = Guid.NewGuid(), Name = "repo", RemoteUrl = "https://dev.azure.com/org/project/_git/repo",
        DefaultBranch = "refs/heads/main", Size = 1234, IsDisabled = true
    };

    [Fact]
    public void Mapper_preserves_identity_branch_size_and_disabled_repositories()
    {
        var project = Project();
        var repository = Repository();
        var row = AdoRepositoryMapper.Map("org", project, repository);
        Assert.Equal("org", row.Org);
        Assert.Equal(project.Id.ToString(), row.ProjectId);
        Assert.Equal(project.Name, row.ProjectName);
        Assert.Equal(repository.Id.ToString(), row.RepositoryId);
        Assert.Equal("repo", row.Name);
        Assert.Equal(repository.RemoteUrl, row.CloneUrl);
        Assert.Equal("refs/heads/main", row.DefaultBranch);
        Assert.Equal(1234L, row.SizeBytes);
        Assert.True(row.IsDisabled);
        repository.DefaultBranch = null;
        repository.IsDisabled = false;
        repository.Size = 0;
        row = AdoRepositoryMapper.Map("org", project, repository);
        Assert.Null(row.DefaultBranch);
        Assert.False(row.IsDisabled);
        Assert.Equal(0L, row.SizeBytes);
        repository.IsDisabled = null;
        Assert.False(AdoRepositoryMapper.Map("org", project, repository).IsDisabled);
    }

    [Fact]
    public async Task Pages_projects_deduplicates_and_resolves_missing_clone_urls()
    {
        var project = Project();
        var other = Project("other");
        var repository = Repository();
        repository.RemoteUrl = null;
        var tokens = new List<string?>();
        var reads = 0;
        var reader = new AdoRepositoryCatalogReader("org", (token, top, ct) =>
        {
            Assert.Equal(100, top);
            tokens.Add(token);
            return Task.FromResult(new AdoProjectPage(token is null ? [project] : [project, other], token is null ? "next" : null));
        }, (id, ct) =>
        {
            Interlocked.Increment(ref reads);
            return Task.FromResult<IReadOnlyList<GitRepository>>([repository, repository]);
        }, (id, repoId, ct) => Task.FromResult(Repository()));
        var result = await reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(result.Complete);
        Assert.Empty(result.Warnings);
        Assert.Equal(new[] { null, "next" }, tokens);
        Assert.Equal(2, reads);
        Assert.Equal(2, result.Repositories.Count);
        Assert.All(result.Repositories, row =>
        {
            Assert.Equal("https://dev.azure.com/org/project/_git/repo", row.CloneUrl);
            Assert.Equal(repository.Id.ToString(), row.RepositoryId);
            Assert.Equal(1234L, row.SizeBytes);
            Assert.True(row.IsDisabled);
        });
        Assert.Null(repository.RemoteUrl);
    }

    [Fact]
    public async Task Project_and_repository_failures_are_partial_with_safe_warnings()
    {
        var good = Project("good");
        var bad = Project("bad");
        var reader = new AdoRepositoryCatalogReader("org",
            (_, _, _) => Task.FromResult(new AdoProjectPage([bad, good, new()], null)),
            (id, _) => id == bad.Id.ToString() ? throw new Exception("secret PAT")
                : Task.FromResult<IReadOnlyList<GitRepository>>([Repository(), new(), new() { Id = Guid.NewGuid(), Name = "missing-url" }]),
            (_, _, _) => throw new Exception("secret PAT"));
        var result = await reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Complete);
        Assert.Single(result.Repositories);
        Assert.Equal(3, result.Warnings.Count);
        Assert.DoesNotContain("secret", string.Join(" ", result.Warnings));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Project_page_failure_or_repeated_token_retains_completed_projects(bool repeat)
    {
        var project = Project();
        var reader = new AdoRepositoryCatalogReader("org", (token, _, _) => token is not null && !repeat
                ? throw new Exception("secret") : Task.FromResult(new AdoProjectPage([project], "repeat")),
            (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository()]),
            (_, _, _) => throw new Exception());
        var result = await reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(result.Complete);
        Assert.Single(result.Repositories);
        Assert.Single(result.Warnings);
        Assert.DoesNotContain("secret", string.Join(" ", result.Warnings));
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("repositories")]
    [InlineData("clone")]
    public async Task Cancellation_propagates_from_every_read(string stage)
    {
        var repository = Repository();
        repository.RemoteUrl = null;
        var reader = new AdoRepositoryCatalogReader("org", (_, _, _) => stage == "projects"
                ? throw new OperationCanceledException() : Task.FromResult(new AdoProjectPage([Project()], null)),
            (_, _) => stage == "repositories" ? throw new OperationCanceledException()
                : Task.FromResult<IReadOnlyList<GitRepository>>([repository]),
            (_, _, _) => throw new OperationCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(TestContext.Current.CancellationToken));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cts.Token));
    }

    [Fact]
    public async Task Repository_reads_have_four_workers_at_most()
    {
        var projects = Enumerable.Range(0, 9).Select(i => Project($"project-{i}")).ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fourStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var maximum = 0;
        var reader = new AdoRepositoryCatalogReader("org",
            (_, _, _) => Task.FromResult(new AdoProjectPage(projects, null)),
            async (_, ct) =>
            {
                var count = Interlocked.Increment(ref active);
                lock (projects) maximum = Math.Max(maximum, count);
                if (count == 4) fourStarted.TrySetResult();
                await release.Task.WaitAsync(ct);
                Interlocked.Decrement(ref active);
                return [Repository()];
            }, (_, _, _) => throw new Exception());
        var read = reader.ReadAsync(TestContext.Current.CancellationToken);
        try
        {
            await fourStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.Equal(4, Volatile.Read(ref active));
        }
        finally { release.TrySetResult(); }
        var result = await read;
        Assert.True(result.Complete);
        Assert.Equal(9, result.Repositories.Count);
        Assert.Equal(4, maximum);
    }

    [Theory]
    [InlineData("project-id")]
    [InlineData("project-name")]
    [InlineData("repo-id")]
    [InlineData("repo-name")]
    [InlineData("clone-url")]
    public void Mapper_rejects_missing_identity_or_clone_url(string missing)
    {
        var project = Project();
        var repository = Repository();
        switch (missing)
        {
            case "project-id": project.Id = Guid.Empty; break;
            case "project-name": project.Name = " "; break;
            case "repo-id": repository.Id = Guid.Empty; break;
            case "repo-name": repository.Name = " "; break;
            case "clone-url": repository.RemoteUrl = " "; break;
        }
        Assert.Throws<ArgumentException>(() => AdoRepositoryMapper.Map("org", project, repository));
    }
}

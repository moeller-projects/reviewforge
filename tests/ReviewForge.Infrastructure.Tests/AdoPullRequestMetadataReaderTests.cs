using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using ReviewForge.Core.Domain;
using ReviewForge.Infrastructure.Ado;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class AdoPullRequestMetadataReaderTests
{
    private static readonly PrKey Key = new("org", "project with spaces", "11111111-1111-1111-1111-111111111111", 42);
    private static GitPullRequest Pr(PullRequestStatus status = PullRequestStatus.Completed) => new()
    {
        PullRequestId = Key.PrId, Title = "Historical title", Status = status,
        Repository = new GitRepository { Id = Guid.Parse(Key.RepositoryId), Name = "Repository",
            ProjectReference = new TeamProjectReference { Name = Key.Project, Id = Guid.Parse("22222222-2222-2222-2222-222222222222") } },
        LastMergeSourceCommit = new GitCommitRef { CommitId = "head" },
    };
    private static AdoPullRequestMetadataReader Reader(Func<PrKey, CancellationToken, Task<GitPullRequest>> read)
        => new("org", new Uri("https://user:private@dev.azure.com/org/?token=private#private"), read);

    [Theory]
    [InlineData(PullRequestStatus.Active, PullRequestState.Active)]
    [InlineData(PullRequestStatus.Completed, PullRequestState.Completed)]
    [InlineData(PullRequestStatus.Abandoned, PullRequestState.Abandoned)]
    [InlineData(PullRequestStatus.NotSet, PullRequestState.Unknown)]
    [InlineData(PullRequestStatus.All, PullRequestState.Unknown)]
    [InlineData((PullRequestStatus)99, PullRequestState.Unknown)]
    public async Task Maps_authoritative_lifecycle_and_display_metadata_without_clone_or_work_item_enrichment(PullRequestStatus status, PullRequestState expected)
    {
        var calls = 0;
        var reader = Reader((key, _) => { calls++; Assert.Equal(Key, key); return Task.FromResult(Pr(status)); });
        var metadata = await reader.ReadAsync(Key, TestContext.Current.CancellationToken);
        Assert.NotNull(metadata);
        Assert.Equal(expected, metadata.State);
        Assert.Equal(Key, metadata.Pr);
        Assert.Equal("Historical title", metadata.Title);
        Assert.Equal("Repository", metadata.RepositoryName);
        Assert.Equal("head", metadata.HeadSha);
        Assert.Equal("https://dev.azure.com/org/project%20with%20spaces/_git/11111111-1111-1111-1111-111111111111/pullrequest/42", metadata.BrowserUrl);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("repository")]
    [InlineData("project")]
    [InlineData("missing-repository")]
    [InlineData("missing-project")]
    public async Task Mismatched_or_incomplete_identity_is_not_evidence_of_closure(string mismatch)
    {
        var pr = Pr();
        switch (mismatch)
        {
            case "id": pr.PullRequestId++; break;
            case "repository": pr.Repository.Id = Guid.NewGuid(); break;
            case "project": pr.Repository.ProjectReference.Name = "other"; break;
            case "missing-repository": pr.Repository = null; break;
            case "missing-project": pr.Repository.ProjectReference = null; break;
        }
        Assert.Null(await Reader((_, _) => Task.FromResult(pr)).ReadAsync(Key, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Wrong_organization_and_precancelled_callers_never_make_a_host_request()
    {
        var calls = 0;
        var reader = Reader((_, _) => { calls++; return Task.FromResult(Pr()); });
        Assert.Null(await reader.ReadAsync(Key with { Org = "other" }, TestContext.Current.CancellationToken));
        Assert.Null(await reader.ReadAsync(Key with { PrId = 0 }, TestContext.Current.CancellationToken));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(Key, cancelled.Token));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Missing_optional_fields_do_not_prevent_known_closed_status_and_source_failures_propagate()
    {
        var pr = Pr();
        pr.Title = null; pr.LastMergeSourceCommit = null; pr.Repository.Name = null;
        var metadata = await Reader((_, _) => Task.FromResult(pr)).ReadAsync(Key, TestContext.Current.CancellationToken);
        Assert.Equal(PullRequestState.Completed, metadata!.State);
        Assert.Null(metadata.Title);
        Assert.Null(metadata.RepositoryName);
        Assert.Null(metadata.HeadSha);
        var failure = new InvalidOperationException("private error");
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => Reader((_, _) => throw failure).ReadAsync(Key, TestContext.Current.CancellationToken)));
    }

    [Fact]
    public async Task Repository_names_and_project_ids_are_supported_without_weakening_identity_checks()
    {
        var pr = Pr();
        var key = Key with { RepositoryId = "Repository", Project = pr.Repository.ProjectReference.Id.ToString() };
        var metadata = await Reader((_, _) => Task.FromResult(pr)).ReadAsync(key, TestContext.Current.CancellationToken);
        Assert.NotNull(metadata);
        Assert.Equal(key, metadata.Pr);
        Assert.Throws<ArgumentException>(() => new AdoPullRequestMetadataReader("org", new Uri("file:///private"), (_, _) => Task.FromResult(pr)));
    }
}

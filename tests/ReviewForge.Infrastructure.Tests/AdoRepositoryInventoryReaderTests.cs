using System.Net;
using System.Reflection;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.Identity;
using Microsoft.VisualStudio.Services.Security;
using Microsoft.VisualStudio.Services.WebApi;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Ado;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class AdoRepositoryInventoryReaderTests
{
    private static readonly Guid ProjectId = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid RepositoryId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static GitRepository Repository(string? branch = "refs/heads/main") => new()
    {
        Id = RepositoryId, Name = "repo", RemoteUrl = "https://dev.azure.com/org/project/_git/repo",
        DefaultBranch = branch
    };

    private static AdoRepositoryInventoryReader Reader(
        Func<string?, int, CancellationToken, Task<AdoProjectPage>>? projects = null,
        Func<string, CancellationToken, Task<IReadOnlyList<GitRepository>>>? repositories = null,
        Func<string, Guid, string, CancellationToken, Task<IReadOnlyList<GitRef>>>? refs = null)
        => new("org",
            projects ?? ((_, _, _) => Task.FromResult(new AdoProjectPage([new() { Id = ProjectId, Name = "project" }], null))),
            repositories ?? ((_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository()])),
            refs ?? ((_, _, _, _) => Task.FromResult<IReadOnlyList<GitRef>>([new() { Name = "refs/heads/main", ObjectId = "head" }])));

    [Fact]
    public async Task Maps_all_repositories_without_any_pull_request_dependency()
    {
        var second = Repository();
        second.Id = Guid.NewGuid();
        second.Name = "no-prs";
        var inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository(), second]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Equal(2, inventory.Repositories.Count);
        Assert.Equal(new OrganizationRepository("org", "project", RepositoryId.ToString(), "repo",
            "https://dev.azure.com/org/project/_git/repo", "refs/heads/main", "head", ProjectId: ProjectId.ToString()), inventory.Repositories[0]);
        Assert.Equal("no-prs", inventory.Repositories[1].Name);
    }

    [Fact]
    public async Task Opaque_project_tokens_survive_short_and_empty_pages_and_duplicate_projects_and_repos()
    {
        var tokens = new List<string?>();
        var visited = new List<string>();
        var reader = Reader(projects: (token, top, _) =>
        {
            Assert.Equal(100, top);
            tokens.Add(token);
            return Task.FromResult(token switch
            {
                null => new AdoProjectPage([new() { Name = "one" }], "opaque +/= token"),
                "opaque +/= token" => new AdoProjectPage([], "last"),
                _ => new AdoProjectPage([new() { Name = "ONE" }, new() { Name = "two" }], null)
            });
        }, repositories: (project, _) =>
        {
            visited.Add(project);
            return Task.FromResult<IReadOnlyList<GitRepository>>([Repository(), Repository()]);
        });
        var inventory = await reader.ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Equal(new[] { null, "opaque +/= token", "last" }, tokens);
        Assert.Equal(new[] { "one", "two" }, visited);
        Assert.Equal(2, inventory.Repositories.Count);
    }

    [Fact]
    public async Task Repository_listing_does_not_apply_project_page_size_to_repositories()
    {
        var repositories = Enumerable.Range(0, 125).Select(_ =>
        {
            var repository = Repository();
            repository.Id = Guid.NewGuid();
            return repository;
        }).ToArray();
        var inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>(repositories))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Equal(125, inventory.Repositories.Count);
        Assert.All(inventory.Repositories, row => Assert.Equal("head", row.HeadSha));
    }

    [Fact]
    public async Task Empty_organization_and_project_are_complete()
    {
        var emptyOrg = await Reader(projects: (_, _, _) => Task.FromResult(new AdoProjectPage([], null)))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(emptyOrg.IsComplete);
        Assert.Empty(emptyOrg.Repositories);
        var emptyProject = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(emptyProject.IsComplete);
        Assert.Empty(emptyProject.Repositories);
    }

    [Fact]
    public async Task Repeated_tokens_stop_and_failed_project_pages_preserve_successful_entries()
    {
        foreach (var repeat in new[] { false, true })
        {
            var calls = 0;
            var inventory = await Reader(projects: (token, _, _) =>
            {
                calls++;
                if (token is not null && !repeat) throw new Exception("secret PAT URL");
                return Task.FromResult(new AdoProjectPage([new() { Name = "project" }], "repeat"));
            }).ReadAsync(TestContext.Current.CancellationToken);
            Assert.False(inventory.IsComplete);
            Assert.Single(inventory.Repositories);
            Assert.Equal(2, calls);
            Assert.DoesNotContain("secret", inventory.ToString());
        }
        var failed = await Reader(projects: (_, _, _) => throw new Exception("secret"))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(failed.IsComplete);
        Assert.Empty(failed.Repositories);
    }

    [Fact]
    public async Task Project_repository_failure_does_not_discard_other_projects()
    {
        var inventory = await Reader(
            projects: (_, _, _) => Task.FromResult(new AdoProjectPage([new() { Name = "bad" }, new() { Name = "good" }], null)),
            repositories: (project, _) => project == "bad" ? throw new Exception("secret")
                : Task.FromResult<IReadOnlyList<GitRepository>>([Repository()]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(inventory.IsComplete);
        Assert.Equal("good", Assert.Single(inventory.Repositories).Project);
    }

    [Fact]
    public async Task Invalid_identities_are_omitted_but_successful_rows_survive()
    {
        var unnamed = Repository();
        unnamed.Name = " ";
        var noId = Repository();
        noId.Id = Guid.Empty;
        var inventory = await Reader(
            projects: (_, _, _) => Task.FromResult(new AdoProjectPage([new() { Name = " " }, new() { Name = "project" }], null)),
            repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([unnamed, noId, Repository()]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.False(inventory.IsComplete);
        Assert.Equal("repo", Assert.Single(inventory.Repositories).Name);
    }

    [Fact]
    public async Task Default_ref_matching_is_exact_case_sensitive_and_rereads_changed_defaults()
    {
        var branch = "refs/heads/main";
        var filters = new List<string>();
        var reader = Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository(branch)]),
            refs: (project, id, filter, _) =>
            {
                Assert.Equal("project", project);
                Assert.Equal(RepositoryId, id);
                filters.Add(filter);
                return Task.FromResult<IReadOnlyList<GitRef>>([
                    new() { Name = branch + "-other", ObjectId = "prefix" },
                    new() { Name = branch.ToUpperInvariant(), ObjectId = "case" },
                    new() { Name = branch, ObjectId = filter }
                ]);
            });
        var first = Assert.Single((await reader.ReadAsync(TestContext.Current.CancellationToken)).Repositories);
        branch = "refs/heads/release/main";
        var second = Assert.Single((await reader.ReadAsync(TestContext.Current.CancellationToken)).Repositories);
        Assert.Equal("refs/heads/main", first.DefaultBranch);
        Assert.Equal("heads/main", first.HeadSha);
        Assert.Equal(branch, second.DefaultBranch);
        Assert.Equal("heads/release/main", second.HeadSha);
        Assert.Equal(new[] { "heads/main", "heads/release/main" }, filters);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Empty_repositories_without_a_default_branch_do_not_read_refs(string? branch)
    {
        var inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository(branch)]),
            refs: (_, _, _, _) => throw new InvalidOperationException("must not read refs"))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        var row = Assert.Single(inventory.Repositories);
        Assert.Null(row.DefaultBranch);
        Assert.Null(row.HeadSha);
        Assert.Null(row.Error);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0000000000000000000000000000000000000000")]
    public async Task Absent_or_unborn_default_ref_has_no_head(string? objectId)
    {
        var inventory = await Reader(refs: (_, _, _, _) => Task.FromResult<IReadOnlyList<GitRef>>([
            new() { Name = "refs/heads/main-old", ObjectId = "not-default" },
            new() { Name = "refs/heads/main", ObjectId = objectId }
        ])).ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Null(Assert.Single(inventory.Repositories).HeadSha);
        var missing = await Reader(refs: (_, _, _, _) => Task.FromResult<IReadOnlyList<GitRef>>([]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(missing.IsComplete);
        Assert.Null(Assert.Single(missing.Repositories).HeadSha);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("refs/heads/")]
    [InlineData("refs/tags/main")]
    public async Task Invalid_default_branch_is_a_safe_error(string branch)
    {
        var inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([Repository(branch)]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Equal("Repository default branch could not be retrieved.", Assert.Single(inventory.Repositories).Error);
    }

    [Theory]
    [InlineData("https://user:PAT@dev.azure.com/org/project/_git/repo?token=PAT#PAT", "https://dev.azure.com/org/project/_git/repo")]
    [InlineData("https://dev.azure.com/org/project/_git/repo", "https://dev.azure.com/org/project/_git/repo")]
    [InlineData("file:///PAT", "")]
    [InlineData("http://dev.azure.com/org/project/_git/repo", "")]
    [InlineData("not-a-url", "")]
    [InlineData(null, "")]
    public async Task Clone_urls_cannot_leak_credentials_query_or_fragment(string? url, string expected)
    {
        var repository = Repository();
        repository.RemoteUrl = url;
        var inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([repository]))
            .ReadAsync(TestContext.Current.CancellationToken);
        var row = Assert.Single(inventory.Repositories);
        Assert.Equal(expected, row.CloneUrl);
        Assert.True(inventory.IsComplete);
        Assert.Equal(expected.Length > 0 ? null : "Repository clone URL could not be retrieved.", row.Error);
        Assert.DoesNotContain("PAT", row.ToString());
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task Only_confirmed_authorization_errors_mark_known_repositories_denied(int status)
    {
        foreach (var sdk in new[] { false, true })
        {
            // The SDK's status-bearing constructor is non-public.
            Exception error = sdk ? (VssServiceResponseException)typeof(VssServiceResponseException).GetConstructor(
                    BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(HttpStatusCode), typeof(string)], null)!
                .Invoke([(HttpStatusCode)status, "secret PAT"])
                : new HttpRequestException("secret PAT", null, (HttpStatusCode)status);
            var inventory = await Reader(refs: (_, _, _, _) => throw error)
                .ReadAsync(TestContext.Current.CancellationToken);
            var row = Assert.Single(inventory.Repositories);
            Assert.True(inventory.IsComplete);
            Assert.Equal(status is 401 or 403, row.AccessDenied);
            Assert.Null(row.HeadSha);
            Assert.Equal("Repository default branch could not be retrieved.", row.Error);
            Assert.DoesNotContain("secret", row.ToString());
        }
    }

    [Fact]
    public async Task Sdk_unauthorized_and_other_head_failures_keep_descriptors_and_successful_heads()
    {
        var denied = Repository();
        denied.Id = Guid.NewGuid();
        var broken = Repository();
        broken.Id = Guid.NewGuid();
        var inventory = await Reader(
            repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([denied, broken, Repository()]),
            refs: (_, id, _, _) => id == denied.Id ? throw new VssUnauthorizedException("secret")
                : id == broken.Id ? throw new InvalidOperationException("secret token URL")
                : Task.FromResult<IReadOnlyList<GitRef>>([new() { Name = "refs/heads/main", ObjectId = "head" }]))
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(inventory.IsComplete);
        Assert.Equal(3, inventory.Repositories.Count);
        Assert.True(inventory.Repositories[0].AccessDenied);
        Assert.False(inventory.Repositories[1].AccessDenied);
        Assert.NotNull(inventory.Repositories[1].Error);
        Assert.Equal("head", inventory.Repositories[2].HeadSha);
        Assert.All(inventory.Repositories, row => Assert.DoesNotContain("secret", row.ToString()));
    }

    [Fact]
    public async Task Sdk_permission_check_failure_marks_known_repository_denied()
    {
        var error = new AccessCheckException(new IdentityDescriptor("user", "id"), "secret token", 1, Guid.NewGuid(), "secret message");
        var inventory = await Reader(refs: (_, _, _, _) => throw error)
            .ReadAsync(TestContext.Current.CancellationToken);
        var row = Assert.Single(inventory.Repositories);
        Assert.True(inventory.IsComplete);
        Assert.True(row.AccessDenied);
        Assert.Equal("Repository default branch could not be retrieved.", row.Error);
        Assert.DoesNotContain("secret", row.ToString());
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("repositories")]
    public async Task Cancellation_after_successful_sdk_calls_is_checked_between_entries(string boundary)
    {
        using var cts = new CancellationTokenSource();
        var reader = Reader(
            projects: (_, _, token) =>
            {
                Assert.Equal(cts.Token, token);
                if (boundary == "projects") cts.Cancel();
                return Task.FromResult(new AdoProjectPage([new() { Name = "project" }], null));
            }, repositories: (_, token) =>
            {
                Assert.Equal(cts.Token, token);
                cts.Cancel();
                return Task.FromResult<IReadOnlyList<GitRepository>>([Repository()]);
            });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cts.Token));
    }

    [Theory]
    [InlineData("projects")]
    [InlineData("repositories")]
    [InlineData("refs")]
    public async Task Cancellation_from_each_sdk_boundary_propagates(string boundary)
    {
        var reader = Reader(
            projects: (_, _, _) => boundary == "projects" ? throw new OperationCanceledException()
                : Task.FromResult(new AdoProjectPage([new() { Name = "project" }], null)),
            repositories: (_, _) => boundary == "repositories" ? throw new OperationCanceledException()
                : Task.FromResult<IReadOnlyList<GitRepository>>([Repository()]),
            refs: (_, _, _, _) => throw new OperationCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancellation_is_checked_before_work_between_repos_and_before_return()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Reader().ReadAsync(cts.Token));
        using var during = new CancellationTokenSource();
        var reader = Reader(refs: (_, _, _, token) =>
        {
            Assert.Equal(during.Token, token);
            during.Cancel();
            return Task.FromResult<IReadOnlyList<GitRef>>([]);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(during.Token));
    }

    [Fact]
    public async Task Invalid_identity_does_not_authoritatively_remove_a_previously_cached_repository()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-inventory-cache-" + Guid.NewGuid().ToString("N"));
        var source = new FakeOrganizationRepositorySource { Inventory = await Reader().ReadAsync(TestContext.Current.CancellationToken) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), root);
        try
        {
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            var malformed = Repository();
            malformed.Name = "";
            source.Inventory = await Reader(repositories: (_, _) => Task.FromResult<IReadOnlyList<GitRepository>>([malformed]))
                .ReadAsync(TestContext.Current.CancellationToken);
            Assert.False(source.Inventory.IsComplete);
            Assert.Empty(source.Inventory.AuthoritativeProjects!);
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            using var snapshot = cache.Acquire("org", "current", RepositoryId.ToString());
            Assert.NotNull(snapshot);
            Assert.Equal("stale", snapshot.Info.State);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Canonical_project_scopes_revoke_and_remove_cached_repositories_after_project_rename()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-renamed-project-" + Guid.NewGuid().ToString("N"));
        var source = new FakeOrganizationRepositorySource { Inventory = await Reader().ReadAsync(TestContext.Current.CancellationToken) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), root);
        try
        {
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            source.Inventory = await Reader(
                projects: (_, _, _) => Task.FromResult(new AdoProjectPage([new() { Id = ProjectId, Name = "renamed" }], null)),
                repositories: (_, _) => throw new HttpRequestException("denied", null, HttpStatusCode.Forbidden))
                .ReadAsync(TestContext.Current.CancellationToken);
            Assert.Contains(ProjectId.ToString(), source.Inventory.DeniedProjects!);
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Null(cache.Acquire("org", "current", RepositoryId.ToString()));
            Assert.Equal("unavailable", Assert.Single(cache.List("org", "current")).State);

            source.Inventory = await Reader().ReadAsync(TestContext.Current.CancellationToken);
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            source.Inventory = await Reader(
                projects: (_, _, _) => Task.FromResult(new AdoProjectPage([
                    new() { Id = ProjectId, Name = "renamed" }, new() { Id = Guid.NewGuid(), Name = "failing" }], null)),
                repositories: (project, _) => project == "failing" ? throw new IOException()
                    : Task.FromResult<IReadOnlyList<GitRepository>>([]))
                .ReadAsync(TestContext.Current.CancellationToken);
            Assert.False(source.Inventory.IsComplete);
            Assert.Contains(ProjectId.ToString(), source.Inventory.AuthoritativeProjects!);
            await cache.RefreshAsync(TestContext.Current.CancellationToken);
            Assert.Empty(cache.List("org", "current"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Listing_denials_are_reported_without_treating_transient_failures_as_denials(int status)
    {
        var denied = new HttpRequestException("secret", null, (HttpStatusCode)status);
        var org = await Reader(projects: (_, _, _) => throw denied).ReadAsync(TestContext.Current.CancellationToken);
        Assert.True(org.AccessDenied);
        var project = await Reader(repositories: (_, _) => throw denied).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Single(project.DeniedProjects!);
        Assert.False(project.AccessDenied);
        var transient = await Reader(repositories: (_, _) => throw new IOException()).ReadAsync(TestContext.Current.CancellationToken);
        Assert.Empty(transient.DeniedProjects!);
    }

    [Fact]
    public async Task Shared_fake_implements_exact_contract_and_supports_failures_and_cancellation()
    {
        var fake = new FakeOrganizationRepositorySource();
        IOrganizationRepositorySource source = fake;
        var empty = await source.GetRepositoriesAsync(TestContext.Current.CancellationToken);
        Assert.True(empty.IsComplete);
        Assert.Empty(empty.Repositories);
        fake.Inventory = new([new("org", "project", "id", "repo", "https://clone", null, null)], false);
        var inventory = await source.GetRepositoriesAsync(TestContext.Current.CancellationToken);
        Assert.False(inventory.IsComplete);
        Assert.Single(inventory.Repositories);
        Assert.Equal(2, fake.Fetches);
        fake.ThrowOnGetRepositories = new InvalidOperationException("failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => source.GetRepositoriesAsync(TestContext.Current.CancellationToken));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source.GetRepositoriesAsync(cts.Token));
    }
}

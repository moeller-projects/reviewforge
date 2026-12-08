using System.ComponentModel;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Filesystem;
using ReviewForge.Infrastructure.Process;
using ReviewForge.Infrastructure.Search;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class RipgrepOrgCodeSearchIntegrationTests
{
    [Fact]
    public async Task Installed_ripgrep_searches_safe_sources_with_fixed_host_argv()
    {
        var runner = new ProcessRunner();
        var ct = TestContext.Current.CancellationToken;
        ProcessRunResult version;
        try { version = await runner.RunAsync(["rg", "--version"], null, TimeSpan.FromSeconds(10), ct); }
        catch (Win32Exception)
        {
            Assert.Skip("Optional integration test: ripgrep is not installed on PATH.");
            return;
        }
        Assert.True(version.Succeeded);
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-rg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var tree = OrgRepositoryPaths.TreePath(root, "repo");
            Directory.CreateDirectory(tree);
            foreach (var name in new[] { "Contract.cs", ".env.local.cs", "secrets.cs", "credentials.cs", "private.key" })
                await File.WriteAllTextAsync(Path.Combine(tree, name), "ContractMarker", ct);
            var manifest = new OrgManifest(1, DateTimeOffset.UtcNow,
                [new("repo", "Project", "Repo", "main", new string('a', 40), DateTimeOffset.UtcNow, OrgSyncState.Synced, null)]);
            var search = new RipgrepOrgCodeSearch(runner, root, new());
            var result = await search.SearchAsync(new("ContractMarker", null, "Project/Repo", true, 100), manifest, ct);
            Assert.Null(result.Error);
            Assert.Equal("Contract.cs", Assert.Single(result.Hits).Path);
            Assert.Equal("ContractMarker", result.Hits[0].Text);
            await File.WriteAllTextAsync(Path.Combine(tree, "Contract.cs"), string.Join('\n', Enumerable.Repeat("ContractMarker", 6)), ct);
            result = await search.SearchAsync(new("ContractMarker", "*.cs", null, true, 100), manifest, ct);
            Assert.Null(result.Error);
            Assert.Equal(5, result.Hits.Count);
            Assert.True(result.Truncated);
        }
        finally { if (Directory.Exists(root)) new FileSystemWorkspaceFs().DeleteDirectory(root, recursive: true); }
    }
}

using System.Text;
using LibGit2Sharp;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Git;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class GitTreeReadTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remote_tip_bootstraps_mirror_then_warmup_fetches_pinned_commit(bool targetedFetch)
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-tree-" + Guid.NewGuid().ToString("N"));
        try
        {
            var remotePath = Path.Combine(root, "remote.git");
            Repository.Init(remotePath, isBare: true);
            string sha;
            using (var repo = new Repository(remotePath))
            {
                var blob = repo.ObjectDatabase.CreateBlob(new MemoryStream(Encoding.UTF8.GetBytes("pinned")));
                var tree = repo.ObjectDatabase.CreateTree(new TreeDefinition().Add("file.txt", blob, Mode.NonExecutableFile));
                var identity = new Signature("author", "author@example.com", DateTimeOffset.UtcNow);
                sha = repo.ObjectDatabase.CreateCommit(identity, identity, "seed", tree, [], false).Sha;
                repo.Refs.Add("refs/heads/main", sha);
            }
            using var scheduler = new GitOperationScheduler(1);
            var git = new LibGit2SharpGitOps(targetedFetch, scheduler);
            var mirror = Path.Combine(root, "mirror.git");
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal(sha, await git.GetRemoteTipAsync(mirror, remotePath, "refs/heads/main", null, ct));
            Assert.Equal(sha, await git.GetRemoteTipAsync(mirror, remotePath, "main", null, ct));
            Assert.Null(await git.GetRemoteTipAsync(mirror, remotePath, "missing", null, ct));
            await git.WarmupMirrorAsync(mirror, remotePath, sha, sha, null, ct);
            Assert.Equal("pinned", (await git.ReadBlobAsync(mirror, sha, "file.txt", 6, ct))!.Text);
            var checkout = Path.Combine(root, "org-tree");
            await git.CloneOrOpenAsync(remotePath, checkout, null, ct, mirror);
            await git.EnsureCommitsAsync(checkout, remotePath, sha, sha, null, ct);
            await git.CheckoutAsync(checkout, sha, ct);
            Assert.Equal("pinned", await File.ReadAllTextAsync(Path.Combine(checkout, "file.txt"), ct));
            string nextSha;
            using (var repo = new Repository(remotePath))
            {
                var blob = repo.ObjectDatabase.CreateBlob(new MemoryStream(Encoding.UTF8.GetBytes("updated")));
                var tree = repo.ObjectDatabase.CreateTree(new TreeDefinition().Add("file.txt", blob, Mode.NonExecutableFile));
                var identity = new Signature("author", "author@example.com", DateTimeOffset.UtcNow);
                nextSha = repo.ObjectDatabase.CreateCommit(identity, identity, "update", tree, [repo.Lookup<Commit>(sha)], false).Sha;
                repo.Refs.Add("refs/heads/main", nextSha, allowOverwrite: true);
            }
            Assert.Equal(nextSha, await git.GetRemoteTipAsync(mirror, remotePath, "refs/heads/main", null, ct));
            await git.WarmupMirrorAsync(mirror, remotePath, nextSha, nextSha, null, ct);
            await git.CloneOrOpenAsync(remotePath, checkout, null, ct, mirror);
            await git.EnsureCommitsAsync(checkout, remotePath, nextSha, nextSha, null, ct);
            await git.CheckoutAsync(checkout, nextSha, ct);
            Assert.Equal("updated", await File.ReadAllTextAsync(Path.Combine(checkout, "file.txt"), ct));
        }
        finally { Delete(root); }
    }

    [Fact]
    public async Task Reads_only_pinned_tree_with_bounded_type_aware_results()
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-tree-" + Guid.NewGuid().ToString("N"));
        try
        {
            Repository.Init(root, isBare: true);
            string sha;
            using (var repo = new Repository(root))
            {
                Blob Blob(byte[] data) => repo.ObjectDatabase.CreateBlob(new MemoryStream(data));
                var text = Blob(Encoding.UTF8.GetBytes("hello"));
                var definition = new TreeDefinition()
                    .Add("docs/readme", text, Mode.NonExecutableFile)
                    .Add("docs/deep/data.txt", text, Mode.NonExecutableFile)
                    .Add("docs/link", Blob(Encoding.UTF8.GetBytes("deep")), Mode.SymbolicLink)
                    .Add("binary", Blob([0, 1]), Mode.NonExecutableFile)
                    .Add("link", Blob(Encoding.UTF8.GetBytes("docs")), Mode.SymbolicLink);
                var identity = new Signature("author", "author@example.com", DateTimeOffset.UtcNow);
                var parent = repo.ObjectDatabase.CreateCommit(identity, identity, "parent",
                    repo.ObjectDatabase.CreateTree(new TreeDefinition()), [], false);
                definition.AddGitLink("module", parent.Id);
                sha = repo.ObjectDatabase.CreateCommit(identity, identity, "pinned",
                    repo.ObjectDatabase.CreateTree(definition), [parent], false).Sha;
            }
            using var scheduler = new GitOperationScheduler(1);
            var git = new LibGit2SharpGitOps(scheduler: scheduler);
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal("hello", (await git.ReadBlobAsync(root, sha, "docs\\readme", 5, ct))!.Text);
            Assert.Equal(new GitBlobRead("hell", false, true, 1), await git.ReadBlobAsync(root, sha, "docs/readme", 4, ct));
            Assert.True((await git.ReadBlobAsync(root, sha, "binary", 10, ct))!.IsBinary);
            Assert.Null(await git.ReadBlobAsync(root, sha, "docs", 10, ct));
            Assert.Null(await git.ReadBlobAsync(root, sha, "missing", 10, ct));
            foreach (var path in new[] { "link", "module" })
            {
                Assert.Null(await git.ReadBlobAsync(root, sha, path, 10, ct));
                Assert.Null(await git.ReadBlobAsync(root, sha, path + "/child", 10, ct));
                Assert.Empty(await git.ListTreeAsync(root, sha, path, ct));
            }
            var grep = await git.GrepTreeAsync(root, sha, "hello", null, "docs/*", new(), ct);
            Assert.Equal("docs/readme", Assert.Single(grep.Hits).Path);
            Assert.Equal("docs/deep/data.txt", Assert.Single((await git.GrepTreeAsync(root, sha, "hello", "docs", "**/*.txt", new(), ct)).Hits).Path);
            Assert.Empty((await git.GrepTreeAsync(root, sha, "hello", "docs/link", null, new(), ct)).Hits);
            Assert.Null(await git.ReadBlobAsync(root, sha, "docs/link/data.txt", 100, ct));
            Assert.NotNull((await git.GrepTreeAsync(root, sha, "[", null, null, new(), ct)).Error);
            foreach (var (budget, reason) in new[]
            {
                (new GitGrepBudget(MaxFileBytes: 1), "max_file_bytes"),
                (new GitGrepBudget(MaxTotalLines: 0), "max_total_lines"),
                (new GitGrepBudget(WallTimeMs: 0), "wall_time"),
            })
            {
                var bounded = await git.GrepTreeAsync(root, sha, "hello", null, null, budget, ct);
                Assert.True(bounded.Truncated);
                Assert.Equal(reason, bounded.TruncationReason);
            }
            Assert.True((await git.GrepTreeAsync(root, sha, "hello", null, null, new(MaxMatches: 0), ct)).Truncated);
            await Assert.ThrowsAsync<InvalidOperationException>(() => git.GrepTreeAsync(root, new string('f', 40), "a", null, null, new(), ct));
            var entries = await git.ListTreeAsync(root, sha, "", ct);
            Assert.Equal(4, entries.Count);
            Assert.Contains(entries, e => e.Path == "module" && e.Kind == GitTreeEntryKind.Submodule);
            Assert.Equal(3, (await git.ListTreeAsync(root, sha, "docs", ct)).Count);
            Assert.Single(await git.ListTreeAsync(root, sha, "docs/deep", ct));
            using (var repo = new Repository(root)) Assert.True(repo.Info.IsBare);
            Assert.Empty(await git.ListTreeAsync(root, sha, "missing", ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => git.ReadBlobAsync(root, new string('f', 40), "file", 10, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => git.ReadBlobAsync(root, "HEAD", "file", 10, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => git.ReadBlobAsync(root, sha, "../file", 10, ct));
        }
        finally { Delete(root); }
    }

    private static void Delete(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }
}

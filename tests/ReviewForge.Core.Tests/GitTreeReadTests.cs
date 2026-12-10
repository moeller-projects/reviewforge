using System.Text;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Analysis;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class GitTreeReadTests
{
    private const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("docs\\a", "docs/a")]
    [InlineData("./docs//a", "docs/a")]
    public void Normalizes_paths(string path, string expected) => Assert.Equal(expected, GitTreePath.Normalize(path));

    [Theory]
    [InlineData("../a")]
    [InlineData("/a")]
    [InlineData("C:/a")]
    [InlineData("a\0")]
    public void Rejects_unsafe_paths(string path) => Assert.Throws<ArgumentException>(() => GitTreePath.Normalize(path));

    [Fact]
    public void Requires_full_sha_and_nonnull_paths()
    {
        GitTreePath.ValidateCommitSha(Sha.ToUpperInvariant());
        Assert.Throws<ArgumentException>(() => GitTreePath.ValidateCommitSha("HEAD"));
        Assert.Throws<ArgumentException>(() => GitTreePath.ValidateCommitSha(new string('z', 40)));
        Assert.Throws<ArgumentException>(() => GitTreePath.ValidateCommitSha(null!));
        Assert.Throws<ArgumentNullException>(() => GitTreePath.Normalize(null!));
    }

    [Fact]
    public void Byte_reads_are_bounded_and_binary_detection_uses_first_8192_bytes()
    {
        var bytes = Encoding.UTF8.GetBytes("hello\nworld\n");
        Assert.Equal(new GitBlobRead("hello", false, true, 1), GitBlobRead.FromBytes(bytes, 5));
        Assert.Equal(2, GitBlobRead.FromBytes(bytes, 100).LineCount);
        Assert.Equal(0, GitBlobRead.FromBytes([], 0).LineCount);
        Assert.Equal(3, GitBlobRead.FromBytes(Encoding.UTF8.GetBytes("a\rb\r\nc\n"), 100).LineCount);
        Assert.True(GitBlobRead.FromBytes([1, 0], 0).IsBinary);
        var lateNul = Enumerable.Repeat((byte)'a', 8193).ToArray();
        lateNul[8192] = 0;
        Assert.False(GitBlobRead.FromBytes(lateNul, 9000).IsBinary);
        Assert.Throws<ArgumentOutOfRangeException>(() => GitBlobRead.FromBytes(bytes, -1));
    }

    [Fact]
    public async Task Fake_reads_lists_and_greps_the_pinned_tree()
    {
        var git = new FakeGitOps();
        git.Trees[("repo", Sha)] = new() { ["docs/a.cs"] = "hello\nhello", ["docs/deep/b.txt"] = "hello", ["binary"] = "\0hello" };
        Assert.Equal("hel", (await git.ReadBlobAsync("repo", Sha, "docs/a.cs", 3, Ct))!.Text);
        Assert.Null(await git.ReadBlobAsync("repo", Sha, "absent", 20, Ct));
        Assert.Equal(new[] { "docs/a.cs", "docs/deep" }, (await git.ListTreeAsync("repo", Sha, "docs", Ct)).Select(x => x.Path));
        var result = await git.GrepTreeAsync("repo", Sha, "hello", "docs", "**/*.cs", new(), Ct);
        Assert.Equal(new[] { 1, 2 }, result.Hits.Select(x => x.Line));
        Assert.All(result.Hits, x => Assert.Equal("docs/a.cs", x.Path));
        Assert.False(result.Truncated);
        Assert.Null(result.Error);
        await Assert.ThrowsAsync<InvalidOperationException>(() => git.ReadBlobAsync("repo", new string('f', 40), "a", 1, Ct));
        git.ThrowOnReadBlob = new IOException("failed");
        await Assert.ThrowsAsync<IOException>(() => git.ReadBlobAsync("repo", Sha, "a", 1, Ct));
    }

    [Theory]
    [InlineData(1, 100, 100, 10000, "max_matches")]
    [InlineData(100, 1, 100, 10000, "max_file_bytes")]
    [InlineData(100, 100, 1, 10000, "max_total_lines")]
    [InlineData(100, 100, 100, 0, "wall_time")]
    public async Task Grep_reports_each_budget(int matches, long bytes, long lines, int ms, string reason)
    {
        var git = new FakeGitOps();
        git.Trees[("repo", Sha)] = new() { ["a"] = "hit\nhit" };
        var result = await git.GrepTreeAsync("repo", Sha, "hit", null, null, new(matches, bytes, lines, ms), Ct);
        Assert.True(result.Truncated);
        Assert.Equal(reason, result.TruncationReason);
    }

    [Theory]
    [InlineData("[")]
    [InlineData("(?=a)")]
    public async Task Invalid_or_unsupported_regex_returns_error(string pattern)
    {
        var git = new FakeGitOps();
        git.Trees[("repo", Sha)] = new();
        Assert.NotNull((await git.GrepTreeAsync("repo", Sha, pattern, null, null, new(), Ct)).Error);
    }

    [Fact]
    public async Task Glob_question_mark_root_star_and_binary_exclusion()
    {
        var git = new FakeGitOps();
        git.Trees[("repo", Sha)] = new() { ["a.cs"] = "hit", ["b.txt"] = "hit", ["dir/c.cs"] = "hit", ["binary.cs"] = "\0hit" };
        Assert.Equal("a.cs", Assert.Single((await git.GrepTreeAsync("repo", Sha, "hit", null, "?.cs", new(), Ct)).Hits).Path);
        Assert.Equal(2, (await git.GrepTreeAsync("repo", Sha, "hit", null, "*.?*", new(), Ct)).Hits.Count);
        Assert.Equal(2, (await git.GrepTreeAsync("repo", Sha, "hit", null, "**.cs", new(), Ct)).Hits.Count);
        Assert.Empty((await git.GrepTreeAsync("repo", Sha, "hit", "missing", null, new(), Ct)).Hits);
        Assert.Empty((await git.ListTreeAsync("repo", Sha, "missing", Ct)));
        Assert.True((await git.ReadBlobAsync("repo", Sha, "binary.cs", 0, Ct))!.IsBinary);
        Assert.Equal(3, (await git.ListTreeAsync("repo", Sha, null, Ct)).Count(e => e.Kind == GitTreeEntryKind.File));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => git.GrepTreeAsync("repo", Sha, "hit", null, null, new(MaxMatches: -1), Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => git.ReadBlobAsync("repo", "HEAD", "a.cs", 100, Ct));
    }

    [Fact]
    public async Task Cancellation_and_unknown_shas_are_explicit()
    {
        var git = new FakeGitOps();
        await Assert.ThrowsAsync<InvalidOperationException>(() => git.ListTreeAsync("repo", Sha, null, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => git.GrepTreeAsync("repo", Sha, "a", null, null, new(), Ct));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => git.ReadBlobAsync("repo", Sha, "a", 10, cts.Token));
    }
}

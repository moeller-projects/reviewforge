using System.Text.Json;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Search;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class RipgrepOrgCodeSearchTests
{
    private static readonly string Root = Path.GetFullPath("org-search-test");
    private static OrgManifestEntry Entry(string id = "repo", OrgSyncState state = OrgSyncState.Synced, string? sha = "sha") =>
        new(id, "Project", "Library", "main", sha, null, state, null);
    private static OrgManifest Manifest(params OrgManifestEntry[] entries) => new(1, DateTimeOffset.UtcNow, entries);
    private static OrgSearchQuery Query(int max = 10) => new("--pattern", "*.cs", null, true, max);
    private static string Match(string path, int line = 2, string text = "content\n") =>
        JsonSerializer.Serialize(new { type = "match", data = new { path = new { text = path }, lines = new { text }, line_number = line } }) + "\n";
    private static string FilePath(string file = "File.cs") => Path.Combine(Root, "org", "trees", "repo", file);

    [Fact]
    public async Task Uses_bounded_argv_and_only_selected_pinned_roots()
    {
        var runner = new FakeProcessRunner();
        var search = new RipgrepOrgCodeSearch(runner, Root, new() { RipgrepPath = "custom-rg", ExcludeGlobs = ["bin/"] });
        await search.SearchAsync(Query() with { RepositoryFilter = "Library" }, Manifest(Entry(), Entry("stale", OrgSyncState.Stale), Entry("failed", OrgSyncState.Failed), Entry("missing", sha: null)), TestContext.Current.CancellationToken);
        var args = Assert.Single(runner.Calls).Argv;
        Assert.Equal("custom-rg", args[0]);
        foreach (var flag in new[] { "--json", "--no-config", "--no-follow", "--hidden", "--fixed-strings", "--max-filesize", "--max-columns", "--max-columns-preview", "--max-count", "--regexp" }) Assert.Contains(flag, args);
        var separator = args.ToList().IndexOf("--");
        Assert.Equal(new[] { Path.Combine(Root, "org", "trees", "repo"), Path.Combine(Root, "org", "trees", "stale") }, args.Skip(separator + 1));
        Assert.True(args.ToList().IndexOf("*.cs") < args.ToList().IndexOf("!*.key"));
        foreach (var denied in new[] { "!**/*.git", "!**/*.git/**", "!**/*.env", "!**/*.env.*", "!**/*.envrc", "!*.pem", "!*.pfx", "!*.p12", "!*.snk", "!**/id_{rsa,dsa,ecdsa,ed25519}", "!**/.kube/config", "!**/*kubeconfig", "!**/.aws/**", "!**/.npmrc", "!**/.pypirc", "!**/appsettings.*.{json,toml}", "!**/*secrets*", "!**/*secrets*/**", "!**/*credentials*", "!**/*credentials*/**" }) Assert.Contains(denied, args);
        Assert.Contains("--glob-case-insensitive", args);
        Assert.Equal("1048576", args[args.ToList().IndexOf("--max-filesize") + 1]);
        Assert.Equal("300", args[args.ToList().IndexOf("--max-columns") + 1]);
        Assert.Equal("5", args[args.ToList().IndexOf("--max-count") + 1]);
        Assert.Contains("!bin/**", args);
        Assert.Equal("--pattern", args[args.ToList().IndexOf("--regexp") + 1]);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("/absolute")]
    [InlineData("C:\\absolute")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public async Task Unsafe_repository_ids_never_reach_process(string id)
    {
        var runner = new FakeProcessRunner();
        var result = await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query(), Manifest(Entry(id)), TestContext.Current.CancellationToken);
        Assert.Empty(runner.Calls);
        Assert.Empty(result.Hits);
    }

    [Theory]
    [InlineData("!*.cs")]
    [InlineData(" ")]
    public async Task Rejects_invalid_query_globs(string glob)
    {
        var runner = new FakeProcessRunner();
        var result = await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query() with { Glob = glob }, Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.NotNull(result.Error);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Bounds_query_and_policy_limits_and_handles_no_roots()
    {
        var runner = new FakeProcessRunner { Result = new(0, Match(FilePath()) + Match(FilePath("Other.cs")), "", false) };
        var search = new RipgrepOrgCodeSearch(runner, Root, new() { MaxHitsPerSearch = 1 });
        var capped = await search.SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.Single(capped.Hits);
        Assert.True(capped.Truncated);
        Assert.NotNull((await search.SearchAsync(Query() with { Glob = new string('a', 257) }, Manifest(Entry()), TestContext.Current.CancellationToken)).Error);
        Assert.NotNull((await search.SearchAsync(Query(0), Manifest(Entry()), TestContext.Current.CancellationToken)).Error);
        Assert.Empty((await search.SearchAsync(Query() with { RepositoryFilter = "unknown" }, Manifest(Entry()), TestContext.Current.CancellationToken)).Hits);
    }

    [Theory]
    [InlineData("/workspace/org/trees/repo", "/workspace/org/trees/repo/a:b\nc.cs", "a:b\nc.cs")]
    [InlineData("C:\\workspace\\org\\trees\\repo", "C:\\workspace\\org\\trees\\repo\\a:b.cs", "a:b.cs")]
    [InlineData("\\\\server\\share\\repo", "\\\\SERVER\\share\\repo\\a:b.cs", "a:b.cs")]
    public void Json_parser_handles_paths_independently_of_host(string root, string path, string expected)
    {
        var result = RipgrepJsonParser.Parse(Match(path), new Dictionary<string, string> { ["repo"] = root }, 10);
        var hit = Assert.Single(result.Hits);
        Assert.Equal(expected, hit.Path);
        Assert.Equal("repo", hit.RepositoryId);
        Assert.Equal(2, hit.Line);
        Assert.Equal("content", hit.Text);
    }

    [Fact]
    public void Parser_drops_partial_records_rejects_escape_and_bounds_preview()
    {
        var roots = new Dictionary<string, string> { ["repo"] = "/root/repo" };
        var output = "{\"type\":\"begin\"}\n" + Match("/root/repo/../secret") + Match("/root/repo/.env") + Match("/root/repository/file") + Match("/root/repo/good", text: new string('a', 500)) + "{\"type\":\"match\"";
        var result = RipgrepJsonParser.Parse(output, roots, 10);
        Assert.Equal(500, Assert.Single(result.Hits).Text.Length);
        Assert.True(result.Truncated);
        Assert.NotNull(RipgrepJsonParser.Parse("bad-json\n", roots, 10).Error);
        Assert.Empty(RipgrepJsonParser.Parse("{\"type\":\"match\",\"data\":{}}\n", roots, 10).Hits);
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, false, false)]
    [InlineData(2, false, true)]
    [InlineData(-1, true, true)]
    public async Task Exit_codes_and_timeouts_are_explicit(int exit, bool timeout, bool error)
    {
        var runner = new FakeProcessRunner { Result = new(exit, "", "secret credential", timeout) };
        var result = await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.Equal(error, result.Error is not null);
        Assert.Equal(timeout, result.Truncated);
        Assert.DoesNotContain("secret", result.Error ?? "");
    }

    [Fact]
    public async Task Saturated_per_file_limit_reports_possible_omitted_matches()
    {
        // rg returns five even if a sixth line matched; conservatively flag the saturated file.
        var output = string.Concat(Enumerable.Range(1, 5).Select(n => Match(FilePath(), n)));
        var runner = new FakeProcessRunner { Result = new(0, output, "", false) };
        var result = await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query(100), Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.Equal(5, result.Hits.Count);
        Assert.True(result.Truncated);
    }

    [Fact]
    public async Task Process_errors_are_safe_but_cancellation_propagates()
    {
        var runner = new FakeProcessRunner { ThrowOnRun = new InvalidOperationException("secret") };
        var search = new RipgrepOrgCodeSearch(runner, Root, new());
        var result = await search.SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("secret", result.Error);
        runner.ThrowOnRun = new OperationCanceledException();
        await Assert.ThrowsAsync<OperationCanceledException>(() => search.SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Invalid_limits_and_empty_patterns_are_explicit_errors()
    {
        var runner = new FakeProcessRunner();
        foreach (var policy in new OrgContextPolicy[] { new() { MaxHitsPerSearch = 0 }, new() { MaxFileBytes = 0 }, new() { SearchTimeoutSeconds = 0 } })
            Assert.NotNull((await new RipgrepOrgCodeSearch(runner, Root, policy).SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken)).Error);
        Assert.NotNull((await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query() with { Pattern = "" }, Manifest(Entry()), TestContext.Current.CancellationToken)).Error);
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("123e4567-e89b-12d3-a456-426614174000")]
    [InlineData("repo_safe-1.0")]
    public async Task Safe_single_segment_ids_are_allowed(string id)
    {
        var runner = new FakeProcessRunner();
        await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query(), Manifest(Entry(id)), TestContext.Current.CancellationToken);
        Assert.Contains(Path.Combine(Root, "org", "trees", id), Assert.Single(runner.Calls).Argv);
    }

    [Fact]
    public async Task Empty_manifests_and_pre_cancelled_calls_do_not_start_processes()
    {
        var runner = new FakeProcessRunner();
        var search = new RipgrepOrgCodeSearch(runner, Root, new());
        Assert.Null((await search.SearchAsync(Query(), OrgManifest.Empty, TestContext.Current.CancellationToken)).Error);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => search.SearchAsync(Query(), Manifest(Entry()), cts.Token));
        Assert.Empty(runner.Calls);
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("Project")]
    [InlineData("library")]
    [InlineData("project/library")]
    public async Task Filters_by_repository_id_or_case_insensitive_names(string filter)
    {
        var runner = new FakeProcessRunner();
        await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query() with { RepositoryFilter = filter, FixedString = false, Glob = null }, Manifest(Entry()), TestContext.Current.CancellationToken);
        var call = Assert.Single(runner.Calls);
        Assert.DoesNotContain("--fixed-strings", call.Argv);
        Assert.Equal(Root, call.WorkingDirectory);
        Assert.Equal(TimeSpan.FromSeconds(10), call.Timeout);
    }

    [Fact]
    public void Parser_bounds_output_skips_invalid_shapes_and_handles_untrusted_paths()
    {
        var roots = new Dictionary<string, string> { ["repo"] = "/root/repo" };
        var invalid = "{\"type\":\"match\",\"data\":{\"path\":{\"bytes\":\"AA==\"}}}\n";
        var output = "\n" + invalid + Match("/root/repo/file", line: 0) + Match("/root/repo/a//b") + Match("/root/repo/./b") + Match("/root/repo/") + Match("/root/repo/good");
        Assert.Single(RipgrepJsonParser.Parse(output, roots, 10).Hits);
        Assert.True(RipgrepJsonParser.Parse(new string(' ', 70000), roots, 10).Truncated);
        Assert.True(RipgrepJsonParser.Parse(Match("/root/repo/good").TrimEnd('\n'), roots, 10).Truncated);
        Assert.NotNull(RipgrepJsonParser.Parse("{\"type\":4}\n", roots, 10).Error);
    }

    [Fact]
    public async Task Propagates_output_truncation()
    {
        var runner = new FakeProcessRunner { Result = new(0, Match(FilePath()), "", false, OutputTruncated: true) };
        var result = await new RipgrepOrgCodeSearch(runner, Root, new()).SearchAsync(Query(), Manifest(Entry()), TestContext.Current.CancellationToken);
        Assert.True(result.Truncated);
        Assert.Single(result.Hits);
    }
}

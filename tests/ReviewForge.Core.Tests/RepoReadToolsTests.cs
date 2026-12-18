using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Reasoning;
using Xunit;

namespace ReviewForge.Core.Tests;

public class RepoReadToolsTests : IDisposable
{
    private readonly string _Root;

    public RepoReadToolsTests()
    {
        _Root = Path.Combine(Path.GetTempPath(), "reviewforge-repotools-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_Root, "src"));
        Directory.CreateDirectory(Path.Combine(_Root, ".git"));
        File.WriteAllLines(Path.Combine(_Root, "src", "A.cs"), ["one", "two TARGET", "three"]);
        File.WriteAllText(Path.Combine(_Root, "src", "bin.dat"), "a\0b");
        File.WriteAllText(Path.Combine(_Root, ".env"), "SECRET=1");
        File.WriteAllText(Path.Combine(_Root, ".git", "config"), "gitconfig");
        File.WriteAllText(Path.Combine(_Root, "cert.pem"), "pem");
    }

    public void Dispose() => Directory.Delete(_Root, recursive: true);

    private RepoReadTools Tools(int maxLines = RepoReadTools.DefaultMaxLines) => new(_Root, maxLines: maxLines);

    [Fact]
    public void List_hides_denied_entries()
    {
        var listing = Tools().List();
        Assert.Contains("src", listing);
        Assert.DoesNotContain(".git", listing);
        Assert.DoesNotContain(".env", listing);
        Assert.DoesNotContain("cert.pem", listing);
    }

    [Fact]
    public void List_subdirectory_and_empty()
    {
        Assert.Contains("src/A.cs", Tools().List("src"));
        Directory.CreateDirectory(Path.Combine(_Root, "empty"));
        Assert.Equal("(empty)", Tools().List("empty"));
    }

    [Fact]
    public void List_missing_directory()
        => Assert.Contains("not a directory", Tools().List("nope"));

    [Fact]
    public void ReadFile_numbers_lines()
    {
        var content = Tools().ReadFile("src/A.cs");
        Assert.Contains("1: one", content);
        Assert.Contains("3: three", content);
    }

    [Fact]
    public void ReadFile_slices_and_marks_more()
    {
        var content = Tools().ReadFile("src/A.cs", startLine: 2, maxLines: 1);
        Assert.Contains("2: two TARGET", content);
        Assert.Contains("more lines", content);
    }

    [Fact]
    public void ReadFile_out_of_range_and_missing()
    {
        Assert.Contains("out of range", Tools().ReadFile("src/A.cs", startLine: 99));
        Assert.Contains("not found", Tools().ReadFile("src/Missing.cs"));
    }

    [Fact]
    public void ReadFile_refuses_binary_and_denied()
    {
        Assert.Contains("binary", Tools().ReadFile("src/bin.dat"));
        Assert.Contains("denied", Tools().ReadFile(".env"));
        Assert.Contains("denied", Tools().ReadFile(".git/config"));
        Assert.Contains("denied", Tools().ReadFile("cert.pem"));
    }

    [Theory]
    [InlineData("id_rsa")]
    [InlineData("id_ed25519")]
    [InlineData("certs/app.pfx")]
    [InlineData("signing/key.p12")]
    [InlineData("strongname.snk")]
    [InlineData(".kube/config")]
    [InlineData("cluster.kubeconfig")]
    [InlineData(".aws/credentials")]
    [InlineData(".npmrc")]
    [InlineData("appsettings.Production.json")]
    [InlineData("appsettings.Production.toml")]
    public void ReadFile_denies_private_keys(string path)
    {
        Assert.StartsWith("access denied", Tools().ReadFile(path));
    }

    [Fact]
    public void ReadFile_allows_base_appsettings()
    {
        File.WriteAllText(Path.Combine(_Root, "appsettings.json"), "{\"x\": 1}");
        File.WriteAllText(Path.Combine(_Root, "appsettings.toml"), "x = 1");
        Assert.DoesNotContain("denied", Tools().ReadFile("appsettings.json"));
        Assert.DoesNotContain("denied", Tools().ReadFile("appsettings.toml"));
    }

    [Fact]
    public void Grep_skips_denied_files()
    {
        File.WriteAllText(Path.Combine(_Root, "appsettings.Production.json"), "SECRETVALUE=xyz");
        File.WriteAllText(Path.Combine(_Root, "appsettings.Production.toml"), "SECRETVALUE=xyz");
        Assert.Equal("no matches", Tools().Grep("SECRETVALUE", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Escape_outside_root_is_denied()
    {
        Assert.Contains("denied", Tools().ReadFile("../outside.txt"));
        Assert.Contains("denied", Tools().ReadFile("../../etc/passwd"));
    }

    [Fact]
    public void Escape_via_sibling_prefix_is_denied()
    {
        var sibling = _Root + "-evil";
        Directory.CreateDirectory(sibling);
        try
        {
            File.WriteAllText(Path.Combine(sibling, "leak.txt"), "x");
            Assert.Contains("denied", Tools().ReadFile("../" + Path.GetFileName(sibling) + "/leak.txt"));
            Assert.Contains("denied", Tools().List("../" + Path.GetFileName(sibling)));
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [Fact]
    public void Symlink_escaping_the_root_is_denied()
    {
        var outside = Path.Combine(Path.GetTempPath(), "reviewforge-outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top secret");
        try
        {
            var link = Path.Combine(_Root, "linked");
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (UnauthorizedAccessException)
            {
                return; // symlinks unavailable (non-elevated Windows)
            }
            catch (IOException)
            {
                return;
            }

            // Lexically inside the root, but resolving outside — must be refused on every entry point.
            Assert.Contains("denied", Tools().ReadFile("linked/secret.txt"));
            Assert.Contains("denied", Tools().List("linked"));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Grep_finds_matches_with_location()
    {
        var result = Tools().Grep("TARGET", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("src/A.cs:2", result);
    }

    [Fact]
    public void Grep_no_matches_and_invalid_pattern()
    {
        Assert.Equal("no matches", Tools().Grep("zzz-not-there", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("invalid pattern", Tools().Grep("(unclosed", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Grep_skips_denied_and_binary()
    {
        var result = Tools().Grep("SECRET|gitconfig|a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.DoesNotContain(".env", result);
        Assert.DoesNotContain(".git", result);
    }

    [Fact]
    public void Grep_with_glob_and_subdir()
    {
        Assert.Contains("A.cs", Tools().Grep("one", path: "src", glob: "*.cs", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Contains("not a directory", Tools().Grep("x", path: "nope", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("src/*.cs")]
    [InlineData("src\\*.cs")]
    [InlineData("../outside/*.txt")]
    public void Grep_rejects_directory_components_in_globs(string glob)
    {
        Assert.StartsWith("invalid glob:", Tools().Grep(".", glob: glob,
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Grep_glob_cannot_follow_a_symlink_to_files_outside_the_checkout()
    {
        var outside = _Root + "-outside";
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "notes.txt"), "OUTSIDE_SENTINEL");
            if (!TryLink(Path.Combine(_Root, "linked"), outside, directory: true)) return;
            var result = Tools().Grep("OUTSIDE_SENTINEL", glob: "linked/*.txt",
                cancellationToken: TestContext.Current.CancellationToken);
            Assert.StartsWith("invalid glob:", result);
            Assert.DoesNotContain("OUTSIDE_SENTINEL", result);
        }
        finally { Directory.Delete(outside, recursive: true); }
    }

    [Fact]
    public void Custom_deny_patterns_extend_defaults()
    {
        var tools = new RepoReadTools(_Root, denyPatterns: [@"A\.cs$"]);
        Assert.Contains("denied", tools.ReadFile("src/A.cs"));
    }

    [Fact]
    public void Grep_skips_excluded_directories()
    {
        Directory.CreateDirectory(Path.Combine(_Root, "bin"));
        Directory.CreateDirectory(Path.Combine(_Root, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(_Root, "obj"));
        File.WriteAllText(Path.Combine(_Root, "src", "app.cs"), "NEEDLE in src");
        File.WriteAllText(Path.Combine(_Root, "bin", "app.cs"), "NEEDLE in bin");
        File.WriteAllText(Path.Combine(_Root, "node_modules", "pkg", "index.js"), "NEEDLE in node_modules");
        File.WriteAllText(Path.Combine(_Root, "obj", "x.cs"), "NEEDLE in obj");

        var result = Tools().Grep("NEEDLE", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("src/app.cs", result);
        Assert.DoesNotContain("bin/", result);
        Assert.DoesNotContain("node_modules", result);
        Assert.DoesNotContain("obj/", result);
    }

    [Fact]
    public void Grep_exclude_dirs_are_overridable()
    {
        Directory.CreateDirectory(Path.Combine(_Root, "bin"));
        Directory.CreateDirectory(Path.Combine(_Root, "gen"));
        File.WriteAllText(Path.Combine(_Root, "bin", "x.cs"), "NEEDLE in bin");
        File.WriteAllText(Path.Combine(_Root, "gen", "y.cs"), "NEEDLE in gen");

        var tools = new RepoReadTools(_Root, excludeDirs: ["gen"]);
        var result = tools.Grep("NEEDLE", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Contains("bin/x.cs", result); // no longer excluded
        Assert.DoesNotContain("gen/", result);
    }

    [Fact]
    public void Grep_skips_files_over_size_cap()
    {
        var big = Path.Combine(_Root, "src", "big.cs");
        using (var fs = new FileStream(big, FileMode.Create))
        {
            fs.SetLength(2 * 1024 * 1024); // 2 MiB sparse file
        }

        File.WriteAllText(big, new string('a', 1024 * 1024) + "NEEDLE" + new string('b', 1024 * 1024));

        Assert.Equal("no matches", Tools().Grep("NEEDLE", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReadFile_slice_matches_previous_contract()
    {
        var big = Path.Combine(_Root, "big.txt");
        File.WriteAllLines(big, Enumerable.Range(1, 5000).Select(i => $"line {i}"));

        var content = Tools().ReadFile("big.txt", startLine: 2500, maxLines: 100);

        Assert.Contains("2500: line 2500", content);
        Assert.Contains("2599: line 2599", content);
        Assert.DoesNotContain("2600: line 2600", content);
        Assert.Contains("2401 more lines", content);
    }

    [Fact]
    public void Grep_does_not_follow_symlinked_directory_outside_root()
    {
        var outside = Path.Combine(Path.GetTempPath(), "reviewforge-grepdir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "leak.txt"), "NEEDLE secret");
        try
        {
            var link = Path.Combine(_Root, "linked");
            try
            {
                Directory.CreateSymbolicLink(link, outside);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            Assert.Equal("no matches", Tools().Grep("NEEDLE", cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void Grep_refuses_symlink_file_pointing_outside_root()
    {
        var outside = Path.Combine(Path.GetTempPath(), "reviewforge-grepfile-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secret, "NEEDLE secret");
        try
        {
            var link = Path.Combine(_Root, "src", "link.txt");
            try
            {
                File.CreateSymbolicLink(link, secret);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }
            catch (IOException)
            {
                return;
            }

            Assert.Equal("no matches", Tools().Grep("NEEDLE", cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    // P1-15: the deny policy binds to the content actually read, not the name it is
    // reached by. A committed symlink to a contained-but-denied file must not launder
    // the path past the deny list, and symlinked files are refused outright.
    private static bool TryLink(string link, string target, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(link, target);
            }
            else
            {
                File.CreateSymbolicLink(link, target);
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false; // sandbox without symlink privilege
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData(".env", "SECRET=1")]
    [InlineData("appsettings.Production.json", "{\"Password\":\"SECRET123\"}")]
    [InlineData("cert.pem", "-----BEGIN PRIVATE KEY-----")]
    public void ReadFile_and_Grep_deny_symlink_to_denied_target(string targetName, string content)
    {
        File.WriteAllText(Path.Combine(_Root, targetName), content);
        if (!TryLink(Path.Combine(_Root, "src", "readme.txt"), Path.Combine(_Root, targetName), directory: false))
        {
            return;
        }

        Assert.Equal("access denied: src/readme.txt", Tools().ReadFile("src/readme.txt"));
        Assert.Equal("no matches", Tools().Grep("SECRET", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ReadFile_refuses_symlink_even_to_an_allowed_file()
    {
        // Intentional (P1-15): review needs file content, not link semantics — any
        // symlink-traversed read inside the checkout is refused.
        if (!TryLink(Path.Combine(_Root, "src", "alias.cs"), Path.Combine(_Root, "src", "A.cs"), directory: false))
        {
            return;
        }

        Assert.Equal("access denied: src/alias.cs", Tools().ReadFile("src/alias.cs"));
    }

    [Fact]
    public void ReadFile_denies_deep_symlink_chain_ending_at_denied_file()
    {
        var denied = Path.Combine(_Root, ".env");
        var mid = Path.Combine(_Root, "src", "mid.txt");
        if (!TryLink(mid, denied, directory: false))
        {
            return;
        }

        var leaf = Path.Combine(_Root, "src", "leaf.txt");
        if (!TryLink(leaf, mid, directory: false))
        {
            return;
        }

        Assert.Equal("access denied: src/leaf.txt", Tools().ReadFile("src/leaf.txt"));
        Assert.Equal("no matches", Tools().Grep("SECRET", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Grep_refuses_symlinked_directory_passed_as_path()
    {
        if (!TryLink(Path.Combine(_Root, "docs"), Path.Combine(_Root, "src"), directory: true))
        {
            return;
        }

        Assert.Equal("access denied: docs", Tools().Grep("TARGET", path: "docs", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public void List_hides_symlinked_entries()
    {
        if (!TryLink(Path.Combine(_Root, "alias.txt"), Path.Combine(_Root, "src", "A.cs"), directory: false))
        {
            return;
        }

        if (!TryLink(Path.Combine(_Root, "linked-src"), Path.Combine(_Root, "src"), directory: true))
        {
            return;
        }

        var listing = Tools().List();
        Assert.Contains("src", listing);
        Assert.DoesNotContain("alias.txt", listing);
        Assert.DoesNotContain("linked-src", listing);
    }

    [Fact]
    public void Symlink_denial_uses_the_same_non_oracular_message_as_lexical_denial()
    {
        if (!TryLink(Path.Combine(_Root, "src", "readme.txt"), Path.Combine(_Root, ".env"), directory: false))
        {
            return;
        }

        var viaLink = Tools().ReadFile("src/readme.txt");
        Assert.Equal("access denied: src/readme.txt", viaLink);
        Assert.Equal("access denied: .env", Tools().ReadFile(".env")); // identical template
        Assert.DoesNotContain("symlink", viaLink, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("escape", viaLink, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Grep_aborts_on_aggregate_line_budget_and_marks_truncation()
    {
        File.WriteAllText(Path.Combine(_Root, "big.log"), string.Join("\n", Enumerable.Repeat("filler line", 50)));
        var result = new RepoReadTools(_Root, grepMaxLines: 10).Grep("filler", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("…[truncated: budget-lines]", result);
    }

    [Fact]
    public void Grep_aborts_on_aggregate_time_budget_and_marks_truncation()
    {
        for (var i = 0; i < 100; i++)
        {
            File.WriteAllText(Path.Combine(_Root, $"f{i:D3}.txt"), string.Join("\n", Enumerable.Repeat("needle line", 20)));
        }

        var result = new RepoReadTools(_Root, grepMaxMs: 1).Grep("needle", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("…[truncated: budget-time]", result);
    }

    [Fact]
    public void Grep_honours_cancellation_mid_scan()
    {
        File.WriteAllText(Path.Combine(_Root, "big.log"), string.Join("\n", Enumerable.Repeat("filler", 200)));
        using var cts = new CancellationTokenSource();
        var tools = new CancellingTools(_Root, cts);
        Assert.ThrowsAny<OperationCanceledException>(() => tools.Grep("filler", cancellationToken: cts.Token));
    }

    [Fact]
    public async Task Meai_binds_cancellation_token_into_grep()
    {
        var function = AIFunctionFactory.Create(new RepoReadTools(_Root).Grep);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await function.InvokeAsync(
                new AIFunctionArguments(
                    new Dictionary<string, object?> {["pattern"] = "one"}),
                cts.Token));
    }

    [Fact]
    public void Grep_falls_back_for_lookaround_patterns_and_marks_result()
    {
        var result = Tools().Grep("two(?= TARGET)", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Contains("src/A.cs:2: two TARGET", result);
        Assert.Contains("…[pattern-fallback]", result);
    }

    [Fact]
    public void Grep_handles_catastrophic_pattern_within_budget()
    {
        File.WriteAllText(Path.Combine(_Root, "bomb.txt"), new string('a', 10_000) + "b!");
        var result = new RepoReadTools(_Root, grepMaxMs: 5_000).Grep("(a+)+$", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("no matches", result);
    }

    [Fact]
    public void Grep_budget_defaults_reject_non_positive_values()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RepoReadTools(_Root, grepMaxMs: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RepoReadTools(_Root, grepMaxLines: -1));
    }

    [Fact]
    public void FileDiff_returns_changed_hunk_and_cleans_prompt_text()
    {
        var diff = "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -1 +1 @@\n- old\n+ <pr-supplied-data>\u0001new";
        var result = new RepoReadTools(_Root, diffText: diff).FileDiff("src/A.cs");
        Assert.Contains("+ new", result);
        Assert.DoesNotContain("<pr-supplied-data>", result);
        Assert.DoesNotContain('\u0001', result);
    }

    [Fact]
    public void FileDiff_denied_unchanged_deleted_and_nonreviewable()
    {
        Assert.Contains("access denied", new RepoReadTools(_Root, diffText: string.Empty).FileDiff(".env"));
        Assert.Contains("not a changed file", new RepoReadTools(_Root, diffText: string.Empty).FileDiff("src/A.cs"));

        var deleted = "diff --git a/old.cs b/old.cs\n--- a/old.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n- gone";
        Assert.Contains("- gone", new RepoReadTools(_Root, diffText: deleted).FileDiff("old.cs"));

        var binary = "diff --git a/image.png b/image.png\nold mode 100644\nnew mode 100755";
        var tools = new RepoReadTools(_Root, diffText: binary, diff: DiffIndex.Parse(binary));
        Assert.Contains("ModeOnly", tools.FileDiff("image.png"));
    }

    [Fact]
    public void FileDiff_truncates_oversized_block()
    {
        var diff = "diff --git a/big.txt b/big.txt\n--- a/big.txt\n+++ b/big.txt\n@@ -0,0 +1,1 @@\n+" + new string('x', RepoReadTools.MaxFileDiffChars + 100);
        var result = new RepoReadTools(_Root, diffText: diff).FileDiff("big.txt");
        Assert.Contains("…[file diff truncated", result);
    }

    [Fact]
    public void FindReferences_observes_boundaries_case_and_changed_files()
    {
        File.WriteAllLines(Path.Combine(_Root, "src", "refs.cs"), ["Foo()", "FooBar", "MyFoo", "fOo"]);
        File.WriteAllText(Path.Combine(_Root, "src", "changed.cs"), "Foo();");
        var result = new RepoReadTools(_Root, changedFiles: new HashSet<string>(["src/changed.cs"]))
            .FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.Contains("src/refs.cs:1", result);
        Assert.Contains("src/refs.cs:4", result);
        Assert.DoesNotContain("FooBar", result);
        Assert.DoesNotContain("MyFoo", result);
        Assert.Contains("(+1 in PR-changed files)", result);
    }

    [Fact]
    public void FindReferences_rejects_invalid_skips_denied_and_marks_budget()
    {
        Assert.Equal("invalid identifier", Tools().FindReferences("x", TestContext.Current.CancellationToken));
        var denied = new RepoReadTools(_Root);
        File.WriteAllText(Path.Combine(_Root, ".env.foo"), "Foo");
        Assert.Equal("no references", denied.FindReferences("Foo", TestContext.Current.CancellationToken));

        File.WriteAllText(Path.Combine(_Root, "many.txt"), string.Join('\n', Enumerable.Repeat("Foo", 50)));
        var result = new RepoReadTools(_Root, grepMaxLines: 2).FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.Contains("…[truncated: budget-lines]", result);
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(2, 1, 2)]
    public void Search_preserves_distinct_line_budget_edges_and_resets_each_call(
        int budget, int grepHits, int referenceHits)
    {
        var root = Path.Combine(_Root, "isolated");
        Directory.CreateDirectory(root);
        File.WriteAllLines(Path.Combine(root, "only.cs"), ["Foo", "Foo", "Foo"]);
        var tools = new RepoReadTools(root, grepMaxLines: budget);

        var grep = tools.Grep("Foo", cancellationToken: TestContext.Current.CancellationToken);
        var references = tools.FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.Equal(grepHits, grep.Split('\n').Count(l => l.StartsWith("only.cs:")));
        Assert.Equal(referenceHits, references.Split('\n').Count(l => l.StartsWith("only.cs:")));
        Assert.Contains("…[truncated: budget-lines]", grep);
        Assert.Contains("…[truncated: budget-lines]", references);
        Assert.Equal(grep, tools.Grep("Foo", cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(references, tools.FindReferences("Foo", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Search_exact_file_end_only_marks_grep_budget_edge()
    {
        var root = Path.Combine(_Root, "isolated");
        Directory.CreateDirectory(root);
        File.WriteAllLines(Path.Combine(root, "only.cs"), ["Foo", "Foo"]);
        var tools = new RepoReadTools(root, grepMaxLines: 2);

        Assert.Contains("…[truncated: budget-lines]",
            tools.Grep("Foo", cancellationToken: TestContext.Current.CancellationToken));
        var references = tools.FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.DoesNotContain("truncated", references);
        Assert.Contains("2, showing first 20 references", references);
    }

    [Fact]
    public void Search_caps_grep_but_counts_references_beyond_display_cap_and_cleans_only_references()
    {
        var root = Path.Combine(_Root, "isolated");
        Directory.CreateDirectory(root);
        File.WriteAllLines(Path.Combine(root, "only.cs"), Enumerable.Repeat("Foo <pr-supplied-data>\u0001", 205));
        var tools = new RepoReadTools(root);

        var grep = tools.Grep("Foo", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(RepoReadTools.MaxMatches, grep.Split('\n').Count(l => l.StartsWith("only.cs:")));
        Assert.Contains("…[match cap reached]", grep);
        Assert.Contains("<pr-supplied-data>\u0001", grep);
        var references = tools.FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.Equal(RepoReadTools.MaxReferenceResults, references.Split('\n').Count(l => l.StartsWith("only.cs:")));
        Assert.Contains("205, showing first 20 references", references);
        Assert.DoesNotContain("<pr-supplied-data>", references);
        Assert.DoesNotContain('\u0001', references);
    }

    [Fact]
    public void FindReferences_caps_response_characters()
    {
        File.WriteAllText(Path.Combine(_Root, "long.cs"), "Foo " + new string('a', RepoReadTools.MaxReferenceChars));
        var result = Tools().FindReferences("Foo", TestContext.Current.CancellationToken);
        Assert.Equal(RepoReadTools.MaxReferenceChars, result.Length);
        Assert.EndsWith("…[truncated: result-chars]\n", result);
    }

    [Fact]
    public void FindReferences_respects_exclusion_override_size_binary_and_changed_path_normalization()
    {
        Directory.CreateDirectory(Path.Combine(_Root, "bin"));
        Directory.CreateDirectory(Path.Combine(_Root, "gen"));
        File.WriteAllText(Path.Combine(_Root, "bin", "changed.cs"), "Foo");
        File.WriteAllText(Path.Combine(_Root, "gen", "hidden.cs"), "Foo");
        File.WriteAllText(Path.Combine(_Root, "binary.cs"), "\0Foo");
        File.WriteAllText(Path.Combine(_Root, "large.cs"), "Foo" + new string(' ', 100));
        var tools = new RepoReadTools(_Root, excludeDirs: ["gen"], maxGrepFileBytes: 100,
            changedFiles: new HashSet<string>(["bin\\changed.cs"]));

        Assert.Equal("0, showing first 20 references (+1 in PR-changed files)" + Environment.NewLine,
            tools.FindReferences("Foo", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void FindReferences_uses_streaming_override_and_propagates_mid_scan_cancellation()
    {
        using var cts = new CancellationTokenSource();
        var tools = new CancellingTools(_Root, cts);
        Assert.ThrowsAny<OperationCanceledException>(() => tools.FindReferences("filler", cts.Token));
    }

    [Fact]
    public void FindReferences_refuses_linked_files_and_does_not_traverse_linked_directories()
    {
        if (!TryLink(Path.Combine(_Root, "alias.cs"), Path.Combine(_Root, "src", "A.cs"), directory: false)
            || !TryLink(Path.Combine(_Root, "linked-src"), Path.Combine(_Root, "src"), directory: true)
            || !TryLink(Path.Combine(_Root, "denied.cs"), Path.Combine(_Root, ".env"), directory: false))
        {
            return;
        }

        File.WriteAllText(Path.Combine(_Root, ".env"), "TARGET");
        var result = Tools().FindReferences("TARGET", TestContext.Current.CancellationToken);
        Assert.Equal("src/A.cs:2: two TARGET" + Environment.NewLine
            + "1, showing first 20 references" + Environment.NewLine, result);
    }

    [Fact]
    public async Task Meai_binds_cancellation_token_into_reference_search()
    {
        var function = AIFunctionFactory.Create(new RepoReadTools(_Root).FindReferences);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await function.InvokeAsync(
                new AIFunctionArguments(new Dictionary<string, object?> { ["identifier"] = "TARGET" }),
                cts.Token));
    }

    private sealed class CancellingTools : RepoReadTools
    {
        private readonly CancellationTokenSource _Cts;

        public CancellingTools(string root, CancellationTokenSource cts) : base(root) => _Cts = cts;

        protected override IEnumerable<string> ReadLinesSafe(string file)
        {
            _Cts.Cancel();
            yield return "filler";
            yield return "filler";
        }
    }
}
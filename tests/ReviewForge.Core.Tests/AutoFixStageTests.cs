using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.AutoFix.Fixers;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class AutoFixStageTests : IDisposable
{
    private static readonly PrKey Key = new("o", "p", "r", 1);

    private readonly string _Root;

    public AutoFixStageTests()
    {
        _Root = Path.Combine(Path.GetTempPath(), "reviewforge-autofix-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_Root);
    }

    public void Dispose() => Directory.Delete(_Root, recursive: true);

    private string WriteFile(string rel, params string[] lines)
    {
        var path = Path.Combine(_Root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Explicit LF seed: fix output must be asserted against a platform-independent
        // line ending, not Environment.NewLine from File.WriteAllLines.
        File.WriteAllText(path, string.Join("\n", lines) + "\n");
        return path;
    }

    private static RichFinding Finding(string rule, string path, int line, string key)
        => new()
        {
            RuleId = rule, Title = "t", Severity = "medium", Category = "bug", Description = "d",
            Anchor = new FindingAnchor(path, line, line), DedupeKey = key,
        };

    private ReviewContext Ctx(PullRequest? pr = null)
    {
        var id = Guid.NewGuid();
        return new(Key, DateTimeOffset.UtcNow, id)
        {
            Fetch = new()
            {
                PullRequest = pr ?? new PullRequest(
                    1, "t", null, "head-sha", "base", "url", false, "creator-1", "PR Author"),
                ChangedFileManifest = [new ChangedFile("script.sh", ChangedFileType.Edit)],
            },
            Repository = new() {RepoDir = _Root, Diff = DiffIndex.Parse(string.Empty)},
        };
    }

    private static AutoFixFindingsStage Stage(
        AutoFixOptions options,
        IChatClient? chat = null,
        Func<RepoPathGuard, IReadOnlySet<string>, HashLineEditor>? editorFactory = null,
        Func<string, string[]>? lineReader = null,
        PlausibilityOptions? plausibility = null)
    {
        var registry = new FindingFixerRegistry(
            [new BashUnquotedVarsFixer(), new BashSetEMissingFixer(), new DockerAddToCopyFixer()]);
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat ?? new ScriptedChatClient()));
        return new AutoFixFindingsStage(
            registry, agent, options,
            NullLogger<AutoFixFindingsStage>.Instance, lineReader, editorFactory, plausibility: plausibility);
    }

    private static AutoFixOptions Options(
        bool enabled = true,
        string[]? authors = null,
        string[]? rules = null,
        int maxFixes = 3,
        bool commands = false,
        bool allowAllRules = false)
        => new()
        {
            Enabled = enabled,
            AllowedAuthors = authors ?? ["creator-1"],
            AllowedRuleIds = rules ?? ["bash.unquoted-vars"],
            AllowAllRules = allowAllRules,
            MaxFixesPerRun = maxFixes,
            EnableThreadFixCommands = commands,
        };

    [Theory]
    [InlineData(TheoreticalMode.Summary)]
    [InlineData(TheoreticalMode.Drop)]
    public async Task Theoretical_fixes_do_not_create_committed_announcement_orphans_across_runs(TheoreticalMode mode)
    {
        var path = WriteFile("script.sh", "echo $name");
        var before = File.ReadAllText(path);
        var options = new AutoFixOptions
        {
            Enabled = true, AllowedAuthors = ["creator-1"], AllowedRuleIds = ["bash.unquoted-vars"],
            PublishMode = AutoFixOptions.ModeCommitOnHead, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.com",
        };
        var plausibility = new PlausibilityOptions { Enabled = true, Route = true, TheoreticalMode = mode };
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        for (var run = 0; run < 2; run++)
        {
            using var ctx = Ctx();
            var finding = Finding("bash.unquoted-vars", "script.sh", 1, "theoretical") with { Likelihood = FindingLikelihood.Theoretical };
            ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
            ctx.Fetch = ctx.Fetch with { CurrentUser = source.User };
            ctx.Reasoning = ctx.Reasoning with { Result = new() { Narrative = new(), Findings = [finding], Uncertainties = [] } };
            await Stage(options, lineReader: _ => throw new InvalidOperationException("Theoretical finding must not reach a fixer"), plausibility: plausibility)
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            Assert.Empty(ctx.AutoFix.AppliedFixes);
            await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new CommitFixesStage(new FakeGitOps(), store, options, NullLogger<CommitFixesStage>.Instance, "test-pat")
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new PublishFindingsStage(source, store, NullLogger<PublishFindingsStage>.Instance, autoFix: options, plausibility: plausibility)
                .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        }
        Assert.Empty(await store.GetUnrepliedPushedFixesAsync(Key, TestContext.Current.CancellationToken));
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.Replies);
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public async Task Duplicate_findings_skip_automatic_fixes_before_reading_the_checkout()
    {
        using var ctx = Ctx();
        var finding = Finding("bash.unquoted-vars", "script.sh", 1, "duplicate");
        finding.Comparison = new("head-sha", FindingComparisonStatus.Duplicate, [7], "Same defect", DateTimeOffset.UtcNow);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
        await Stage(Options(), lineReader: _ => throw new InvalidOperationException("Duplicate must not reach a fixer"))
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Null(finding.AppliedFix);
        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Theory]
    [InlineData(FindingComparisonStatus.NoMatch)]
    [InlineData(FindingComparisonStatus.Uncertain)]
    public async Task Non_duplicate_same_key_findings_remain_eligible_for_automatic_fixes(FindingComparisonStatus status)
    {
        var path = WriteFile("script.sh", "echo $name");
        using var ctx = Ctx();
        var finding = Finding("bash.unquoted-vars", "script.sh", 1, "same-key");
        finding.Comparison = new("head-sha", status, status == FindingComparisonStatus.NoMatch ? [] : [7], "New impact is not covered", DateTimeOffset.UtcNow);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
        await Stage(Options()).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.NotNull(finding.AppliedFix);
        Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("echo $name\n", File.ReadAllText(path));
    }

    private sealed class RecordingEditor : HashLineEditor
    {
        public int ApplyRangeCalls;
        public int WriteCalls;

        public RecordingEditor(RepoPathGuard guard, IReadOnlySet<string> writable)
            : base(guard, writable)
        {
        }

        public override EditResult ApplyRange(
            string relativePath, int startLine, int endLine, string replacement, string expectedRangeHash)
        {
            ApplyRangeCalls++;
            return base.ApplyRange(relativePath, startLine, endLine, replacement, expectedRangeHash);
        }

        public override void WriteAllLines(string relativePath, string[] lines)
        {
            WriteCalls++;
            base.WriteAllLines(relativePath, lines);
        }
    }

    [Fact]
    public void Stage_exposes_expected_name()
    {
        var stage = Stage(Options());

        Assert.Equal("auto-fix-findings", stage.Name);
    }

    private sealed class CorruptingRestoreEditor(
        RepoPathGuard guard,
        IReadOnlySet<string> writable,
        Action corrupt)
        : HashLineEditor(guard, writable)
    {
        public override string[] ReadAllLines(string relativePath)
        {
            var lines = base.ReadAllLines(relativePath);
            corrupt();
            return lines;
        }
    }

    // ---- gate 1: enabled + author allowlist ----

    [Fact]
    public async Task Disabled_options_are_a_no_op()
    {
        var abs = WriteFile("script.sh", "echo $name");
        var before = File.ReadAllBytes(abs);
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(enabled: false)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task Non_allowlisted_author_gets_no_fixes()
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx(new PullRequest(
            1, "t", null, "head-sha", "base", "url", false, "intruder-9", "Mallory"));
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(authors: ["creator-1"])).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
    }

    [Fact]
    public async Task Display_name_alone_never_matches_the_allowlist()
    {
        // ADO display names are user-editable and non-unique: the allowlist matches
        // the immutable creator id only, so a spoofed display name gains nothing.
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(authors: ["pr author"])).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
    }

    [Fact]
    public async Task Empty_author_allowlist_disables_even_when_enabled()
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(authors: [])).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Unknown_allowed_rule_id_matches_nothing()
    {
        WriteFile("script.sh", "echo $name");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(rules: ["docker.add-vs-copy"])).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Allow_all_rules_uses_every_registered_fixer_instead_of_allowlist()
    {
        WriteFile("Dockerfile", "ADD app.txt /app/");
        var ctx = Ctx();
        ctx.Fetch = ctx.Fetch with {ChangedFileManifest = [new ChangedFile("Dockerfile", ChangedFileType.Edit)]};
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("docker.add-vs-copy", "Dockerfile", 1, "docker-key")]};

        await Stage(Options(rules: [], allowAllRules: true)).ExecuteAsync(ctx, CancellationToken.None);

        var fix = Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("COPY app.txt /app/", fix.Proposal.Replacement);
    }

    [Fact]
    public async Task Empty_registered_rule_intersection_still_processes_commands()
    {
        var ctx = CommandCtx("echo $name");
        var chat = EditScriptThenDone(1, "echo \"$name\"");

        await Stage(Options(commands: true, rules: []), chat: chat)
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.AutoFix.AppliedFixes);
    }

    // ---- deterministic pass ----

    [Fact]
    public async Task Allowlisted_finding_gets_fix_and_zero_writes()
    {
        var abs = WriteFile("script.sh", "echo $name");
        var before = File.ReadAllBytes(abs);
        RecordingEditor? recording = null;
        var factoryInvoked = false;
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(
                Options(),
                editorFactory: (guard, writable) =>
                {
                    factoryInvoked = true;
                    recording = new RecordingEditor(guard, writable);
                    return recording;
                })
            .ExecuteAsync(ctx, CancellationToken.None);

        var fix = Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("k1", fix.DedupeKey);
        Assert.Equal(FixOrigin.Deterministic, fix.Proposal.Origin);
        Assert.Equal("echo \"$name\"", fix.Proposal.Replacement);
        Assert.Same(fix, ctx.Validation.AcceptedFindings[0].AppliedFix);
        // Zero-write path: the deterministic pass never constructs an editor and never writes.
        Assert.False(factoryInvoked);
        Assert.Null(recording);
        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task Fixer_decline_leaves_plain_finding()
    {
        var abs = WriteFile("script.sh", "echo \"$name\""); // already quoted → decline
        var before = File.ReadAllBytes(abs);
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options()).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Null(ctx.Validation.AcceptedFindings[0].AppliedFix);
        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task Skips_findings_without_key_anchor_or_with_downgraded_anchor()
    {
        WriteFile("script.sh", "echo $name");
        var noKey = Finding("bash.unquoted-vars", "script.sh", 1, "k") with {DedupeKey = null};
        var downgraded = Finding("bash.unquoted-vars", "script.sh", 1, "k2");
        downgraded.AnchorDowngraded = true;
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [noKey, downgraded]};

        await Stage(Options()).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Missing_file_is_skipped_without_failing_the_run()
    {
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "ghost.sh", 1, "k1")]};

        await Stage(Options()).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Corrupting_editor_restore_fails_safety_check_before_publish()
    {
        var ctx = CommandCtx("echo $name");
        var abs = Path.Combine(_Root, "script.sh");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Stage(
                Options(commands: true),
                chat: EditScriptThenDone(1, "echo \"$name\""),
                editorFactory: (guard, writable) =>
                    new CorruptingRestoreEditor(
                        guard, writable, () => File.WriteAllText(abs, "corrupted")))
            .ExecuteAsync(ctx, CancellationToken.None));

        Assert.Contains("poisoning", ex.Message);
        Assert.Empty(ctx.AutoFix.AppliedFixes);
    }

    [Fact]
    public async Task Two_fixes_in_one_file_attach_in_finding_order_without_writes()
    {
        var abs = WriteFile("script.sh", "echo $one", "echo $two");
        var before = File.ReadAllBytes(abs);
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings =
            [
                Finding("bash.unquoted-vars", "script.sh", 1, "k1"),
                Finding("bash.unquoted-vars", "script.sh", 2, "k2"),
            ],
        };

        await Stage(Options(maxFixes: 3)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, ctx.AutoFix.AppliedFixes.Count);
        Assert.Equal("k1", ctx.AutoFix.AppliedFixes[0].DedupeKey);
        Assert.Equal("k2", ctx.AutoFix.AppliedFixes[1].DedupeKey);
        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task MaxFixesPerRun_caps_deterministic_fixes()
    {
        WriteFile("script.sh", "echo $one", "echo $two", "echo $three");
        var ctx = Ctx();
        ctx.Validation = ctx.Validation with
        {
            AcceptedFindings =
            [
                Finding("bash.unquoted-vars", "script.sh", 1, "k1"),
                Finding("bash.unquoted-vars", "script.sh", 2, "k2"),
                Finding("bash.unquoted-vars", "script.sh", 3, "k3"),
            ],
        };

        await Stage(Options(maxFixes: 2)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, ctx.AutoFix.AppliedFixes.Count);
    }

    // ---- commanded pass ----

    private ReviewContext CommandCtx(string fileContent, int threadId = 42, string? instruction = null)
    {
        var abs = WriteFile("script.sh", fileContent);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var commandText = instruction is null ? "/fixit" : $"/fixit {instruction}";
        var ctx = Ctx();
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(threadId, null, ReviewThreadStatus.Active,
                    [new ThreadComment("creator-1", "PR Author", false, commandText, t0)],
                    new ThreadAnchor("script.sh", 1, 1)),
            ],
        };
        return ctx;
    }

    private static ScriptedChatClient EditThenDone(
        string absPath,
        string relPath,
        int line,
        string replacement,
        string summary = "quoted the variable.")
    {
        var lines = File.ReadAllLines(absPath);
        var hash = HashLine.Of(lines[line - 1]);
        return new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls((
                "EditFile",
                new Dictionary<string, object?>
                {
                    ["path"] = relPath,
                    ["edits"] = new List<object>
                    {
                        new Dictionary<string, object?>
                        {
                            ["fromHash"] = hash,
                            ["toHash"] = null,
                            ["fromLine"] = null,
                            ["toLine"] = null,
                            ["replacement"] = replacement,
                        },
                    },
                })),
            ScriptedChatClient.FunctionCalls((
                "TaskDone", new Dictionary<string, object?> {["reviewSummary"] = summary})));
    }

    private ScriptedChatClient EditScriptThenDone(
        int line,
        string replacement,
        string summary = "quoted the variable.")
        => EditThenDone(
            Path.Combine(_Root, "script.sh"), "script.sh", line, replacement, summary);

    [Fact]
    public async Task Suppressed_automatic_fix_does_not_consume_the_budget_for_an_explicit_author_command()
    {
        using var ctx = CommandCtx("echo $name");
        var duplicate = Finding("bash.unquoted-vars", "script.sh", 1, "duplicate");
        duplicate.Comparison = new("head-sha", FindingComparisonStatus.Duplicate, [7], "Same defect", DateTimeOffset.UtcNow);
        ctx.Validation = ctx.Validation with { AcceptedFindings = [duplicate] };
        await Stage(Options(commands: true, maxFixes: 1), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Null(duplicate.AppliedFix);
        Assert.Equal(42, Assert.Single(ctx.AutoFix.AppliedFixes).Proposal.SourceThreadId);
        Assert.Contains("echo $name", File.ReadAllText(Path.Combine(_Root, "script.sh")));
    }

    [Fact]
    public async Task Command_happy_path_captures_fix_and_reverts()
    {
        var ctx = CommandCtx("echo $name");
        var abs = Path.Combine(_Root, "script.sh");
        var before = File.ReadAllBytes(abs);

        await Stage(Options(commands: true), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        var fix = Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("thread-42", fix.DedupeKey);
        Assert.Equal(FixOrigin.LlmCommanded, fix.Proposal.Origin);
        Assert.Equal(42, fix.Proposal.SourceThreadId);
        Assert.Equal("script.sh", fix.Proposal.FilePath);
        Assert.Equal("echo \"$name\"", fix.Proposal.Replacement);
        Assert.Equal("quoted the variable.", fix.Proposal.Rationale);
        Assert.Empty(ctx.AutoFix.FixCommandReplies);
        Assert.Equal(before, File.ReadAllBytes(abs)); // reverted
    }

    [Fact]
    public async Task Failed_author_pass_reverts_without_masking_failure()
    {
        var ctx = CommandCtx("echo $name");
        var abs = Path.Combine(_Root, "script.sh");
        var before = File.ReadAllBytes(abs);
        var failure = new InvalidOperationException("author pass failed");
        var chat = EditScriptThenDone(1, "echo \"$name\"");
        chat.ThrowOnResponse = failure;
        chat.ThrowOnResponseAfterCalls = 1;
        var observed = await Record.ExceptionAsync(() => Stage(Options(commands: true), chat: chat).ExecuteAsync(ctx, CancellationToken.None));
        Assert.Same(failure, observed);
        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task Command_revert_preserves_file_without_trailing_newline()
    {
        var ctx = CommandCtx("echo $name");
        var abs = Path.Combine(_Root, "script.sh");
        File.WriteAllText(abs, "echo $name");
        var before = File.ReadAllBytes(abs);

        await Stage(Options(commands: true), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(before, File.ReadAllBytes(abs));
    }

    [Fact]
    public async Task Command_out_of_diff_gets_polite_reply()
    {
        var ctx = CommandCtx("echo $name");
        ctx.Fetch = ctx.Fetch with {ChangedFileManifest = [new ChangedFile("other.sh", ChangedFileType.Edit)]};

        await Stage(Options(commands: true), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        var reply = Assert.Single(ctx.AutoFix.FixCommandReplies);
        Assert.Equal(42, reply.ThreadId);
        Assert.Contains("isn't part of the current diff", reply.Text);
    }

    [Fact]
    public async Task Command_agent_decline_gets_polite_reply()
    {
        var ctx = CommandCtx("echo $name");
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls((
                "TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "no safe fix"})));

        await Stage(Options(commands: true), chat: chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        var reply = Assert.Single(ctx.AutoFix.FixCommandReplies);
        Assert.Contains("couldn't derive a safe fix", reply.Text);
    }

    [Fact]
    public async Task Active_finding_thread_does_not_suppress_its_fix_command()
    {
        var ctx = CommandCtx("echo $name");
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(
                    42, "existing-finding", ReviewThreadStatus.Active,
                    [
                        new ThreadComment("reviewforge-bot", "reviewforge bot", true, "finding comment", DateTimeOffset.UtcNow.AddMinutes(-3)),
                        new ThreadComment("creator-1", "PR Author", false, "/fixit", DateTimeOffset.UtcNow.AddMinutes(-1)),
                    ],
                    new ThreadAnchor("script.sh", 1, 1)),
            ],
        };

        await Stage(Options(commands: true), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Empty(ctx.AutoFix.FixCommandReplies);
    }

    [Fact]
    public async Task Command_dedupes_against_this_runs_deterministic_fix()
    {
        var ctx = CommandCtx("echo $name");
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(commands: true, maxFixes: 3), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.AutoFix.AppliedFixes); // only the deterministic fix
        var reply = Assert.Single(ctx.AutoFix.FixCommandReplies);
        Assert.Contains("already being fixed", reply.Text);
    }

    [Fact]
    public async Task Command_budget_exhaustion_invites_requeue()
    {
        WriteFile("other.sh", "echo $x");
        var ctx = CommandCtx("echo $name");
        ctx.Validation = ctx.Validation with {AcceptedFindings = [Finding("bash.unquoted-vars", "script.sh", 1, "k1")]};

        await Stage(Options(commands: true, maxFixes: 1), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.AutoFix.AppliedFixes); // deterministic fix consumed the budget
        var reply = Assert.Single(ctx.AutoFix.FixCommandReplies);
        Assert.Contains("budget for this run is exhausted", reply.Text);
        Assert.Contains("Reply /fixit again", reply.Text);
    }

    [Fact]
    public async Task Non_author_command_is_ignored_entirely()
    {
        WriteFile("script.sh", "echo $name");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var ctx = Ctx();
        ctx.Fetch = ctx.Fetch with
        {
            Threads =
            [
                new ReviewThread(42, null, ReviewThreadStatus.Active,
                    [new ThreadComment("someone-else", "Reviewer", false, "/fixit", t0)],
                    new ThreadAnchor("script.sh", 1, 1)),
            ],
        };

        await Stage(Options(commands: true)).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Empty(ctx.AutoFix.FixCommandReplies);
    }

    [Theory]
    [InlineData("../sentinel")]
    [InlineData("")]
    public async Task Malformed_command_anchor_is_rejected_without_agent_call(string anchorPath)
    {
        WriteFile("script.sh", "echo $name");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        var ctx = Ctx();
        ctx.Fetch = ctx.Fetch with
        {
            ChangedFileManifest = [new ChangedFile(anchorPath, ChangedFileType.Edit)],
            Threads =
            [
                new ReviewThread(42, null, ReviewThreadStatus.Active,
                    [new ThreadComment("creator-1", "PR Author", false, "/fixit", t0)],
                    new ThreadAnchor(anchorPath, 1, 1)),
            ],
        };
        var chat = new ScriptedChatClient();

        await Stage(Options(commands: true), chat: chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task Commands_disabled_by_default()
    {
        var ctx = CommandCtx("echo $name");

        await Stage(Options(commands: false), chat: EditScriptThenDone(1, "echo \"$name\""))
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Empty(ctx.AutoFix.AppliedFixes);
        Assert.Empty(ctx.AutoFix.FixCommands);
    }

    [Fact]
    public async Task Revert_fails_the_run_when_the_file_vanishes_mid_pass()
    {
        var ctx = CommandCtx("echo $name");
        var abs = Path.Combine(_Root, "script.sh");

        await Assert.ThrowsAnyAsync<Exception>(() => Stage(
                Options(commands: true),
                chat: EditScriptThenDone(1, "echo \"$name\""),
                editorFactory: (guard, writable) => new CorruptingRestoreEditor(
                    guard, writable,
                    () =>
                    {
                        File.Delete(abs);
                        Directory.CreateDirectory(abs);
                    }))
            .ExecuteAsync(ctx, CancellationToken.None));

        Assert.True(Directory.Exists(abs));
        Assert.Empty(Directory.EnumerateFiles(_Root, "*.rf-revert.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Command_with_blank_summary_uses_default_rationale()
    {
        var ctx = CommandCtx("echo $name");

        await Stage(
                Options(commands: true),
                chat: EditScriptThenDone(1, "echo \"$name\"", summary: "   "))
            .ExecuteAsync(ctx, CancellationToken.None);

        var fix = Assert.Single(ctx.AutoFix.AppliedFixes);
        Assert.Equal("addresses the review comment with a minimal edit", fix.Proposal.Rationale);
    }
}
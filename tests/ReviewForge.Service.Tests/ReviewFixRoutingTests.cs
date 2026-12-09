using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ReviewFixRoutingTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "routing-" + Guid.NewGuid().ToString("N"));
    private static readonly PrKey Key = new("org", "project", "repo", 1);
    public ReviewFixRoutingTests() => Directory.CreateDirectory(Path.Combine(_Root, "findings"));
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Manual_scope_is_exact_even_with_an_earlier_eligible_competitor(AutoFixPublishMode mode)
    {
        var source = new FakePullRequestSource { RetainPublicationEvidence = true };
        source.ChangedFiles = [new("a.cs", ChangedFileType.Edit), new("z.cs", ChangedFileType.Edit)];
        source.Threads = [new(1, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1)),
            new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("z.cs", 1, 1))];
        var store = new FakeFindingStore();
        var git = new FakeGitOps { LocalHeadSha = source.Pr.SourceCommitSha,
            AfterCheckout = repo => { File.WriteAllText(Path.Combine(repo, "a.cs"), "old\n"); File.WriteAllText(Path.Combine(repo, "z.cs"), "old\n"); },
            Diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-old\n+old\ndiff --git a/z.cs b/z.cs\n--- a/z.cs\n+++ b/z.cs\n@@ -1 +1 @@\n-old\n+old\n" };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "reviewed" })),
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "z.cs",
                ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = ReviewForge.Core.Analysis.HashLine.Of("old"), ["replacement"] = "new" } } })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Fixed z." })));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId],
                PublishMode = mode, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" });
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow, FixThreadId: 7);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
        var checkpoint = (await store.GetFixContinuationAsync(request.RunId, TestContext.Current.CancellationToken))!;
        Assert.NotNull(await store.GetSourcePublicationAsync(request.RunId, TestContext.Current.CancellationToken));
        Assert.Null(checkpoint.Selection.SourceReview);
        Assert.Equal(7, Assert.Single(checkpoint.Selection.Items).Command!.ThreadId);
        Assert.Equal(7, Assert.Single(source.Replies).ThreadId);
        if (mode == AutoFixPublishMode.Suggestion)
            Assert.Equal("z.cs", Assert.Single(source.PostedSuggestions).Anchor.FilePath);
        else Assert.Equal(["z.cs"], Assert.Single(git.Commits).Paths);
        Assert.True(Assert.Single(store.Runs).LastObservedCommentAt < source.Threads[0].Comments[0].PublishedAt);
    }

    [Fact]
    public async Task Suppressed_duplicate_has_no_automatic_edit_or_fabricated_source_binding()
    {
        var ct = TestContext.Current.CancellationToken;
        const string content = "var stаte = 1;\n";
        const string rule = "homoglyph/mixed-script-identifier";
        var key = ReviewForge.Core.Analysis.DedupeKey.Compute(rule, "a.cs", content.Trim());
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(9, "earlier-report", ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "Existing report", DateTimeOffset.UtcNow.AddMinutes(-1))], new("a.cs", 1, 1))];
        var store = new FakeFindingStore();
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + content,
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), content) };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.Text(System.Text.Json.JsonSerializer.Serialize(new { key, status = "Duplicate", threadIds = new[] { 9 }, reason = "Same issue" })));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true, AllowAllRules = true, AllowedAuthors = [source.Pr.CreatorId] },
            findingFixers: [new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer(rule)]);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        var envelope = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
        Assert.True(envelope.IsComplete);
        Assert.Empty(envelope.FindingBindings);
        Assert.Null(await store.GetFixContinuationAsync(request.RunId, ct));
        Assert.Empty(source.PostedFindings); Assert.Empty(source.PostedSuggestions); Assert.Empty(git.Commits);
        Assert.Contains("duplicate suppressed: 1", envelope.Progress.SummaryBody);
        Assert.Equal(ReviewerVote.WaitingForAuthor, source.Votes.Last().Vote);
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Configured_selector_freezes_all_51_candidates_and_only_acceptance_spends_the_budget(AutoFixPublishMode mode)
    {
        var lines = Enumerable.Range(1, 51).Select(i => $"old{i}").ToArray();
        var original = string.Join('\n', lines) + "\n";
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = Enumerable.Range(1, 51).Select(i => new ReviewThread(i, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow.AddTicks(i))], new("a.cs", i, i))).ToList();
        var store = new FakeFindingStore(); var git = new FakeGitOps { LocalHeadSha = "head-sha",
            Diff = "+++ b/a.cs\n@@ -1,51 +1,51 @@\n" + string.Concat(lines.Select(line => $"-{line}\n+{line}\n")),
            AfterCheckout = repo => File.WriteAllText(Path.Combine(repo, "a.cs"), original) };
        var responses = new List<Microsoft.Extensions.AI.ChatResponse>
        { ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })) };
        responses.AddRange(Enumerable.Range(1, 50).Select(_ => ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" }))));
        responses.Add(ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "a.cs",
            ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = ReviewForge.Core.Analysis.HashLine.Of("old51"), ["replacement"] = "new51" } } })));
        responses.Add(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Fixed last" })));
        var chat = new ScriptedChatClient(responses.ToArray());
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId],
            MaxFixesPerRun = 1, PublishMode = mode, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
        var checkpoint = (await store.GetFixContinuationAsync(request.RunId, TestContext.Current.CancellationToken))!;
        Assert.Equal(51, checkpoint.Selection.Items.Length); Assert.Equal(1, checkpoint.Selection.Policy.MaxAppliedFixes);
        Assert.True(checkpoint.IsComplete); Assert.Equal(FixContinuationStatus.Completed, checkpoint.Progress[50].Status);
        Assert.All(checkpoint.Progress.Take(50), p => Assert.Equal(FixContinuationStatus.Skipped, p.Status));
        Assert.Single(checkpoint.Progress.Where(p => p.Publication is not null));
        Assert.Equal(51, source.Replies.Count); Assert.Equal(53, chat.Calls);
        Assert.DoesNotContain(source.Replies, reply => reply.Text.Contains("budget", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Existing_owned_source_target_keeps_its_exact_old_anchor_while_fix_uses_the_current_range()
    {
        const string original = "var stаte = 1;\n";
        const string rule = "homoglyph/mixed-script-identifier";
        var key = ReviewForge.Core.Analysis.DedupeKey.Compute(rule, "a.cs", original.TrimEnd());
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(9, key, ReviewThreadStatus.Active,
            [new(source.User.Id, source.User.DisplayName, true, "older owned report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))];
        var store = new FakeFindingStore(); var git = new FakeGitOps { LocalHeadSha = "head-sha",
            Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + original,
            AfterCheckout = repo => File.WriteAllText(Path.Combine(repo, "a.cs"), original) };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.Text(System.Text.Json.JsonSerializer.Serialize(new { key, status = "NoMatch", threadIds = Array.Empty<int>(), reason = "New impact" })));
        var options = new AutoFixOptions { Enabled = true, AllowAllRules = true, AllowedAuthors = [source.Pr.CreatorId] };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options,
            findingFixers: [new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer(rule)]);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
        var checkpoint = (await store.GetFixContinuationAsync(request.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete); Assert.Equal(9, checkpoint.Progress[0].ThreadId);
        Assert.Equal(1, Assert.Single(source.PostedSuggestions).Anchor.StartLine);
        Assert.Empty(source.PostedFindings);
        Assert.All(source.Replies, reply => Assert.Equal(9, reply.ThreadId));
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Configured_automatic_homoglyph_fix_needs_no_command_and_never_uses_resolve_verification(AutoFixPublishMode mode)
    {
        const string original = "var stаte = 1;\n";
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var store = new FakeFindingStore();
        var checkouts = new List<string>();
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+var stаte = 1;\n",
            AfterCheckout = repo => { checkouts.Add(repo); File.WriteAllText(Path.Combine(repo, "a.cs"), original); } };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed." })));
        var options = new AutoFixOptions { Enabled = true, AllowedAuthors = [source.Pr.CreatorId], AllowAllRules = true,
            PublishMode = mode, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            resolve: new ResolveOptions { Enabled = false, VerifyCommand = ["must-not-run"] }, autoFix: options,
            findingFixers: [new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier")]);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        source.AfterPost = () =>
        {
            Assert.All(checkouts, path => Assert.Equal(original, File.ReadAllText(Path.Combine(path, "a.cs"))));
            Assert.NotNull(store.GetFixContinuationAsync(request.RunId, CancellationToken.None).GetAwaiter().GetResult());
            Assert.Empty(git.Commits);
        };
        git.AfterCommit = () => Assert.True(Assert.Single(store.Runs).Success);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
        var checkpoint = (await store.GetFixContinuationAsync(request.RunId, TestContext.Current.CancellationToken))!;
        Assert.True(checkpoint.IsComplete);
        Assert.Null(Assert.Single(checkpoint.Selection.Items).Command);
        Assert.Single(source.PostedFindings);
        Assert.DoesNotContain("```suggestion", source.PostedFindingBodies[0]);
        Assert.Equal(1, chat.Calls);
        Assert.Equal(original, File.ReadAllText(Path.Combine(checkouts[0], "a.cs")));
        Assert.Equal(mode == AutoFixPublishMode.CommitOnHead ? 1 : 0, git.Pushes.Count);
        if (mode == AutoFixPublishMode.Suggestion) Assert.Contains("var state = 1;", Assert.Single(source.PostedSuggestions).Body);
    }

    [Fact]
    public async Task Enabling_command_handling_later_reuses_the_unconsumed_original_command()
    {
        var ct = TestContext.Current.CancellationToken; var at = DateTimeOffset.UtcNow.AddMinutes(-1);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", at)], new("a.cs", 1, 1))];
        var store = new FakeFindingStore(); var git = new FakeGitOps { LocalHeadSha = "head-sha",
            Diff = "+++ b/a.cs\n@@ -1 +1 @@\n-old\n+old\n", AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        static Microsoft.Extensions.AI.ChatResponse Done() => ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" }));
        var chat = new ScriptedChatClient(Done());
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true, EnableThreadFixCommands = false, AllowedAuthors = [source.Pr.CreatorId] });
        var first = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using (var ctx = new ReviewContext(Key, first.EnqueuedAt, first.RunId) { PublishGuard = () => true })
            await builder.Build(RunKind.Review, first, ctx).RunAsync(ctx, ct);
        Assert.Null(await store.GetFixContinuationAsync(first.RunId, ct)); Assert.Empty(source.Replies);
        Assert.True((await store.GetRunAsync(first.RunId, ct))!.LastObservedCommentAt < at);
        chat.Reset(Done(), Done());
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] });
        var second = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using (var ctx = new ReviewContext(Key, second.EnqueuedAt, second.RunId) { PublishGuard = () => true, ForceReview = true })
            await builder.Build(RunKind.Review, second, ctx).RunAsync(ctx, ct);
        var checkpoint = (await store.GetFixContinuationAsync(second.RunId, ct))!;
        Assert.Equal(7, Assert.Single(checkpoint.Selection.Items).Command!.ThreadId);
        Assert.True(checkpoint.IsComplete); Assert.Single(source.Replies); Assert.Empty(git.Commits);
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Configured_review_freezes_commands_before_source_publication_then_continues(AutoFixPublishMode mode)
    {
        var path = Path.Combine(_Root, "a.cs");
        File.WriteAllText(path, "old\n");
        var source = new FakePullRequestSource { RetainPublicationEvidence = true };
        source.ChangedFiles = [new("a.cs", ChangedFileType.Edit)];
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var store = new FakeFindingStore();
        var git = new FakeGitOps { RepoDir = _Root, LocalHeadSha = source.Pr.SourceCommitSha,
            AfterCheckout = repo => File.WriteAllText(Path.Combine(repo, "a.cs"), "old\n"), Diff = "diff --git a/a.cs b/a.cs\n--- a/a.cs\n+++ b/a.cs\n@@ -1 +1 @@\n-old\n+old\n" };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "reviewed" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "declined" })));
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true,
            AllowedAuthors = [source.Pr.CreatorId], PublishMode = mode, MaxFixesPerRun = 1,
            CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            resolve: new ResolveOptions { Enabled = false, VerifyCommand = ["must-not-run"] }, autoFix: options);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, TestContext.Current.CancellationToken);
        var checkpoint = await store.GetFixContinuationAsync(request.RunId, TestContext.Current.CancellationToken);
        Assert.NotNull(checkpoint);
        Assert.Equal(1, checkpoint.Selection.Policy.MaxAppliedFixes);
        Assert.Equal(7, Assert.Single(checkpoint.Selection.Items).Command!.ThreadId);
        Assert.True(checkpoint.IsComplete);
        Assert.Equal("old\n", File.ReadAllText(path));
        Assert.Empty(git.Commits);
        Assert.Single(source.Replies);
        Assert.True(Assert.Single(store.Runs).Success);
    }
}

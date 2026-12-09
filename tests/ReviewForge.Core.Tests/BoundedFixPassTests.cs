using System.Text;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class BoundedFixPassTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-bounded-pass-" + Guid.NewGuid().ToString("N"));
    public BoundedFixPassTests() => Directory.CreateDirectory(_Root);
    public void Dispose() => Directory.Delete(_Root, true);

    private static ChatResponse Edit(string path = "A.cs") => ScriptedChatClient.FunctionCalls(("EditFile",
        new Dictionary<string, object?> { ["path"] = path,
            ["edits"] = new[] { new LineEdit(null, null, 1, 1, "changed") } }));
    private static ChatResponse Done() => ScriptedChatClient.FunctionCalls(("TaskDone",
        new Dictionary<string, object?> { ["reviewSummary"] = "fixed" }));

    private Task<BoundedFixPassResult> Run(ScriptedChatClient chat, AutoFixPublishMode mode, int iterations = 5,
        CancellationToken ct = default) => BoundedFixPass.RunAsync(new NativeReviewAgent(new FakeChatClientFactory(chat)),
        "fix only the authorized file", new ContextStore(), _Root, new HashSet<string> { "A.cs" }, iterations, mode, ct);

    [Theory]
    [InlineData("old\r\n", true)]
    [InlineData("old", false)]
    [InlineData("old\n", false)]
    public async Task Suggestion_returns_detached_changes_and_restores_exact_bytes(string content, bool bom)
    {
        var original = (bom ? Encoding.UTF8.GetPreamble() : []).Concat(Encoding.UTF8.GetBytes(content)).ToArray();
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllBytes(path, original);
        var result = await Run(new ScriptedChatClient(Edit(), Done()), AutoFixPublishMode.Suggestion, ct: TestContext.Current.CancellationToken);
        var change = Assert.Single(result.Changes);
        Assert.Equal("A.cs", change.FilePath);
        Assert.Equal("changed", change.Replacement);
        Assert.False(result.Incomplete);
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Null(result.Pass.Editor.GetSessionChange("other.cs"));
        Assert.Empty(Directory.GetFiles(_Root, "*.tmp"));
    }

    [Theory]
    [InlineData(1, 1, "x\ny", 1, 1, "x\ny")]
    [InlineData(1, 2, "x", 1, 2, "x")]
    [InlineData(1, 1, "", 1, 1, "")]
    [InlineData(1, 1, "x\na", 1, 1, "x\na")]
    [InlineData(3, 3, "c\nx", 3, 3, "c\nx")]
    public async Task Detached_change_uses_original_coordinates_not_replacement_extent(int from, int to,
        string replacement, int expectedStart, int expectedEnd, string expectedReplacement)
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "a\nb\nc\n");
        var edit = ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        { ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(null, null, from, to, replacement) } }));
        var result = await Run(new ScriptedChatClient(edit, Done()), AutoFixPublishMode.Suggestion, ct: TestContext.Current.CancellationToken);
        var change = Assert.Single(result.Changes);
        Assert.Equal(expectedStart, change.StartLine);
        Assert.Equal(expectedEnd, change.EndLine);
        Assert.Equal(expectedReplacement, change.Replacement);
        Assert.Equal("a\nb\nc\n", File.ReadAllText(Path.Combine(_Root, "A.cs")));
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Completed_trailing_whitespace_removal_is_not_discarded(AutoFixPublishMode mode)
    {
        const string original = "value  \n";
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, original);
        var edit = ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?>
        { ["path"] = "A.cs", ["edits"] = new[] { new LineEdit(null, null, 1, 1, "value") } }));
        var result = await Run(new ScriptedChatClient(edit, Done()), mode, ct: TestContext.Current.CancellationToken);
        var change = Assert.Single(result.Changes);
        Assert.Equal(new FixFileChange("A.cs", 1, 1, "value"), change);
        Assert.Equal(mode == AutoFixPublishMode.Suggestion ? original : "value\n", File.ReadAllText(path));
        if (mode == AutoFixPublishMode.CommitOnHead)
        {
            result.Pass.Editor.RevertFile("A.cs");
            Assert.Equal(original, File.ReadAllText(path));
        }
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Provider_failure_after_edit_restores_before_editor_is_returned(AutoFixPublishMode mode)
    {
        var original = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("old\r\n")).ToArray();
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllBytes(path, original);
        var error = new InvalidOperationException("provider failed after tool write");
        var chat = new ScriptedChatClient(Edit()) { ThrowOnResponse = error, ThrowOnResponseAfterCalls = 1 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(chat, mode, ct: TestContext.Current.CancellationToken));
        Assert.Equal(1, chat.Calls);
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Cancellation_after_edit_restores_without_using_cancelled_token(AutoFixPublishMode mode)
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old");
        using var cts = new CancellationTokenSource();
        var chat = new ScriptedChatClient(Edit()) { ThrowOnResponse = new OperationCanceledException(cts.Token),
            ThrowOnResponseAfterCalls = 1, CancelOnResponseFailure = cts };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(chat, mode, ct: cts.Token));
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion)]
    [InlineData(AutoFixPublishMode.CommitOnHead)]
    public async Task Incomplete_pass_discards_changes_and_restores(AutoFixPublishMode mode)
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old");
        var result = await Run(new ScriptedChatClient(Edit()), mode, iterations: 1, ct: TestContext.Current.CancellationToken);
        Assert.True(result.Incomplete);
        Assert.Empty(result.Changes);
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion, 1)]
    [InlineData(AutoFixPublishMode.CommitOnHead, 0)]
    public async Task Explicit_AutoFix_suggestion_policy_accepts_partial_suggestions_only(AutoFixPublishMode mode, int accepted)
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old");
        var result = await BoundedFixPass.RunAsync(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(Edit()))),
            "fix", new ContextStore(), _Root, new HashSet<string> { "A.cs" }, 1, mode,
            TestContext.Current.CancellationToken, completionPolicy: FixPassCompletionPolicy.AllowPartialSuggestion);
        Assert.True(result.Incomplete);
        Assert.Equal(accepted, result.Changes.Count);
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Fact]
    public async Task Commit_keeps_completed_edits_and_editor_can_revert_for_verification_failure()
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old");
        var result = await Run(new ScriptedChatClient(Edit(), Done()), AutoFixPublishMode.CommitOnHead, ct: TestContext.Current.CancellationToken);
        Assert.Single(result.Changes);
        Assert.Equal("changed\n", File.ReadAllText(path));
        result.Pass.Editor.RevertFile("A.cs");
        Assert.Equal("old", File.ReadAllText(path));
    }

    [Fact]
    public async Task Other_eligible_files_cannot_be_edited_and_decline_keeps_bytes()
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "old");
        File.WriteAllText(Path.Combine(_Root, "B.cs"), "other");
        var result = await Run(new ScriptedChatClient(Edit("B.cs"), Done()), AutoFixPublishMode.CommitOnHead, ct: TestContext.Current.CancellationToken);
        Assert.Empty(result.Changes);
        Assert.False(result.Incomplete);
        Assert.Equal("old", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal("other", File.ReadAllText(Path.Combine(_Root, "B.cs")));
    }

    [Fact]
    public async Task Snapshot_precedes_the_first_provider_call_not_just_the_first_tool_read()
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "original");
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("failed before editor return") };
        chat.BeforeResponse = _ => File.WriteAllText(path, "changed before tool read");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(chat, AutoFixPublishMode.Suggestion,
            ct: TestContext.Current.CancellationToken));
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Fact]
    public async Task Multi_file_suggestion_captures_changes_then_restores_every_authorized_file()
    {
        File.WriteAllText(Path.Combine(_Root, "A.cs"), "first");
        File.WriteAllText(Path.Combine(_Root, "B.cs"), "second");
        var chat = new ScriptedChatClient(Edit(), Edit("B.cs"), Done());
        var result = await BoundedFixPass.RunAsync(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            "bounded fix", new ContextStore(), _Root, new HashSet<string> { "A.cs", "B.cs" }, 5,
            AutoFixPublishMode.Suggestion, TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Changes.Count);
        Assert.Equal("first", File.ReadAllText(Path.Combine(_Root, "A.cs")));
        Assert.Equal("second", File.ReadAllText(Path.Combine(_Root, "B.cs")));
    }

    [Fact]
    public async Task Rollback_failure_is_visible_and_leaves_no_temporary_file()
    {
        var path = Path.Combine(_Root, "A.cs");
        File.WriteAllText(path, "old");
        var chat = new ScriptedChatClient(Edit(), Done());
        chat.BeforeResponse = calls =>
        {
            if (calls != 1) return;
            File.Delete(path);
            Directory.CreateDirectory(path);
        };
        await Assert.ThrowsAnyAsync<Exception>(() => Run(chat, AutoFixPublishMode.Suggestion,
            ct: TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(_Root, "*.tmp"));
    }

    [Fact]
    public async Task One_failed_rollback_does_not_leave_other_authorized_files_dirty()
    {
        var first = Path.Combine(_Root, "A.cs");
        var second = Path.Combine(_Root, "B.cs");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        var chat = new ScriptedChatClient(Edit(), Edit("B.cs"), Done());
        chat.BeforeResponse = calls =>
        {
            if (calls != 2) return;
            File.Delete(first);
            Directory.CreateDirectory(first);
        };
        await Assert.ThrowsAnyAsync<Exception>(() => BoundedFixPass.RunAsync(
            new NativeReviewAgent(new FakeChatClientFactory(chat)), "bounded fix", new ContextStore(), _Root,
            new HashSet<string> { "A.cs", "B.cs" }, 5, AutoFixPublishMode.Suggestion,
            TestContext.Current.CancellationToken));
        Assert.Equal("second", File.ReadAllText(second));
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("../outside.cs")]
    [InlineData("other.cs")]
    public void Snapshot_cannot_bypass_path_or_writable_guards(string path)
    {
        var editor = new HashLineEditor(new RepoPathGuard(_Root), new HashSet<string> { "A.cs" });
        Assert.Throws<InvalidOperationException>(() => editor.CaptureSnapshot(path));
    }

    [Fact]
    public void Snapshot_retains_first_observed_bytes_and_missing_files_are_not_snapshotted()
    {
        var path = Path.Combine(_Root, "A.cs");
        var editor = new HashLineEditor(new RepoPathGuard(_Root), new HashSet<string> { "A.cs" });
        Assert.False(editor.CaptureSnapshot("A.cs"));
        File.WriteAllText(path, "original");
        Assert.True(editor.CaptureSnapshot("A.cs"));
        File.WriteAllText(path, "modified");
        Assert.True(editor.CaptureSnapshot("A.cs"));
        editor.RevertFile("A.cs");
        Assert.Equal("original", File.ReadAllText(path));
    }

    [Fact]
    public async Task Invalid_iterations_are_rejected_before_provider_calls()
    {
        var chat = new ScriptedChatClient();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Run(chat, AutoFixPublishMode.Suggestion, 0,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task Invalid_mode_is_rejected_before_provider_or_file_writes()
    {
        var chat = new ScriptedChatClient(Edit(), Done());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Run(chat, (AutoFixPublishMode)123, ct: TestContext.Current.CancellationToken));
        Assert.Equal(0, chat.Calls);
    }
}

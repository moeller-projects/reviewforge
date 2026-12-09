using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class FixContinuationStoreTests : IDisposable
{
    private readonly string _Path = Path.Combine(Path.GetTempPath(), $"fix-continuation-{Guid.NewGuid():N}.db");
    private string ConnectionString => $"Data Source={_Path};Pooling=False";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private async Task<IFixContinuationStore> Store(bool fake)
    {
        if (fake) return new FakeFindingStore();
        await new SqliteDatabaseInitializer(ConnectionString).InitializeAsync(Ct);
        return new SqliteFindingStore(ConnectionString);
    }

    private static FixContinuationSelection Selection() => new(Guid.NewGuid(), "pinned-head",
        new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.PerFix, null, null, 8),
        [new("finding-key", FixOrigin.Deterministic, new("a.cs", 3, 3, "fixed", "why"), null, null),
         new("thread-23", FixOrigin.LlmCommanded, null,
             new(23, new("b.cs", 7, 9), "only this", "quoted"),
             new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(2)).AddTicks(1234))]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Prepared_suggestion_survives_SQLite_reopen_and_ambiguous_post_or_reply(bool replyFailure)
    {
        var store = await Store(false);
        var run = Guid.NewGuid();
        var pr = new PrKey("org", "project", "repo", 1);
        var selection = new FixContinuationSelection(run, "head-sha",
            new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.Single, null, null, 2),
            [new("finding-key", FixOrigin.Deterministic, new("a.cs", 1, 1, "fixed", "why"), null, null)]) { Pr = pr };
        await store.CreateFixContinuationAsync(selection, Ct);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(42, "finding-key", ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("deterministic must not use a model") };
        FixCheckpointBoundary Boundary(IFixContinuationStore storage) => new(storage, source, git,
            new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
        var root = _Path + ".workspace";
        try
        {
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using (var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", Ct))
            {
                await File.WriteAllTextAsync(Path.Combine(checkout.Path, "a.cs"), "old\r\n", Ct);
                await Boundary(store).BindTargetAsync(pr, run, "finding-key", 42, () => true, Ct);
                Assert.Single(await Boundary(store).PrepareAsync(pr, run, checkout, () => true, Ct));
                Assert.Equal("old\r\n", await File.ReadAllTextAsync(Path.Combine(checkout.Path, "a.cs"), Ct));
            }
            if (replyFailure) source.AfterReply = (_, _) => throw new IOException("reply response lost");
            else source.AfterSuggestionPost = () => throw new IOException("post response lost");
            await Assert.ThrowsAsync<IOException>(() => Boundary(store).PublishSuggestionsAsync(pr, run, () => true, Ct));
            source.AfterReply = null;
            source.AfterSuggestionPost = null;
            store = new SqliteFindingStore(ConnectionString);
            Assert.False((await store.GetFixContinuationAsync(run, Ct))!.IsComplete);
            await Boundary(store).PublishSuggestionsAsync(pr, run, () => true, Ct);
            Assert.True((await new SqliteFindingStore(ConnectionString).GetFixContinuationAsync(run, Ct))!.IsComplete);
            Assert.Single(source.PostedSuggestions);
            Assert.Single(source.Replies);
            Assert.Equal(42, source.Replies[0].ThreadId);
            Assert.Empty(source.StatusChanges);
            Assert.Equal(0, chat.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopened_private_commit_budget_retries_A_then_accepts_B_when_A_declines(bool fake)
    {
        var store = await Store(fake);
        var run = Guid.NewGuid();
        var pr = new PrKey("org", "project", "repo", 1);
        var items = Enumerable.Range(1, 2).Select(i => new SelectedFixWork($"command:{i}", FixOrigin.LlmCommanded,
            null, new(i, new("a.cs", i, i), "only this", "quote"), DateTimeOffset.UtcNow.AddTicks(i))).ToImmutableArray();
        await store.CreateFixContinuationAsync(new(run, "head-sha", new(AutoFixPublishMode.CommitOnHead,
            AutoFixCommitGranularity.Single, "bot", "bot@example.com", 2) { MaxAppliedFixes = 1 }, items) { Pr = pr }, Ct);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)], Threads = items.Select((item, i) =>
                new ReviewThread(i + 1, null, ReviewThreadStatus.Active, [], item.Command!.Anchor)).ToList() };
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        static Microsoft.Extensions.AI.ChatResponse Done() => ScriptedChatClient.FunctionCalls(("TaskDone",
            new Dictionary<string, object?> { ["reviewSummary"] = "done" }));
        static Microsoft.Extensions.AI.ChatResponse Edit(int line) => ScriptedChatClient.FunctionCalls(("EditFile",
            new Dictionary<string, object?> { ["path"] = "a.cs", ["edits"] = new[]
                { new ReviewForge.Core.Editing.LineEdit(null, null, line, line, "changed") } }));
        var chat = new ScriptedChatClient(Edit(1), Done());
        FixCheckpointBoundary Boundary() => new(store, source, git,
            new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
        foreach (var (item, i) in items.Select((item, i) => (item, i)))
            await Boundary().BindTargetAsync(pr, run, item.Key, i + 1, () => true, Ct);
        var root = _Path + ".workspace";
        try
        {
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using (var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", Ct))
            {
                await File.WriteAllTextAsync(Path.Combine(checkout.Path, "a.cs"), "old\nold", Ct);
                Assert.Equal("command:1", Assert.Single(await Boundary().PrepareAsync(pr, run, checkout, () => true, Ct)).Key);
            }
            if (!fake) store = new SqliteFindingStore(ConnectionString);
            Assert.Equal(FixContinuationStatus.BudgetDeferred, (await store.GetFixContinuationAsync(run, Ct))!.Progress[1].Status);
            chat.Reset(Done(), Edit(2), Done());
            using var fresh = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", Ct);
            await File.WriteAllTextAsync(Path.Combine(fresh.Path, "a.cs"), "old\nold", Ct);
            await Boundary().RecoverCommitsAsync(pr, run, fresh, () => true, Ct);
            var accepted = await Boundary().PrepareAsync(pr, run, fresh, () => true, Ct);
            Assert.Equal("command:2", Assert.Single(accepted).Key);
            await Boundary().CommitAsync(pr, run, fresh, accepted, () => true, Ct);
            if (!fake) store = new SqliteFindingStore(ConnectionString);
            var completed = (await store.GetFixContinuationAsync(run, Ct))!;
            Assert.True(completed.IsComplete);
            Assert.Equal(items[1], completed.Selection.Items[1]);
            Assert.Single(git.Pushes);
            Assert.Equal(2, Assert.Single(source.Replies).ThreadId);
            Assert.Equal(5, chat.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SQLite_reopen_cannot_make_a_conflicting_selected_suggestion_publishable()
    {
        var store = await Store(false);
        var run = Guid.NewGuid();
        var pr = new PrKey("org", "project", "repo", 1);
        await store.CreateFixContinuationAsync(new(run, "head-sha",
            new(AutoFixPublishMode.Suggestion, AutoFixCommitGranularity.Single, null, null, 2),
            [new("first", FixOrigin.Deterministic, new("a.cs", 1, 1, "first", "safe"), null, null),
             new("second", FixOrigin.Deterministic, new("a.cs", 1, 1, "second", "safe"), null, null)]) { Pr = pr }, Ct);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(42, "first", ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1)),
            new(43, "second", ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("no model needed") };
        FixCheckpointBoundary Boundary(IFixContinuationStore storage) => new(storage, source, git,
            new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
        await Boundary(store).BindTargetAsync(pr, run, "first", 42, () => true, Ct);
        await Boundary(store).BindTargetAsync(pr, run, "second", 43, () => true, Ct);
        var saved = (await store.GetFixContinuationAsync(run, Ct))!;
        await store.AdvanceFixContinuationAsync(run, saved.Revision, "first", saved.Progress[0] with
        { Status = FixContinuationStatus.PublicationReady, Publication = new("saved first output", new("a.cs", 1, 1), "first") }, Ct);
        store = new SqliteFindingStore(ConnectionString);
        var root = _Path + ".workspace";
        try
        {
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", Ct);
            await File.WriteAllTextAsync(Path.Combine(checkout.Path, "a.cs"), "original\r\n", Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary(store).PrepareAsync(pr, run, checkout, () => true, Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Boundary(store).PublishSuggestionsAsync(pr, run, () => true, Ct));
            Assert.Equal("original\r\n", await File.ReadAllTextAsync(Path.Combine(checkout.Path, "a.cs"), Ct));
            Assert.Equal(FixContinuationStatus.Selected, (await store.GetFixContinuationAsync(run, Ct))!.Progress[1].Status);
            Assert.Empty(source.PostedSuggestions);
            Assert.Equal(0, chat.Calls);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Budget_deferral_roundtrips_reopens_retries_and_retains_pending_work(bool fake)
    {
        var store = await Store(fake);
        var selection = Selection();
        selection = selection with { Policy = new(AutoFixPublishMode.CommitOnHead,
            AutoFixCommitGranularity.Single, "bot", "bot@example.com", 2) { MaxAppliedFixes = 1 } };
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        var findingStore = (IFindingStore)store;
        await findingStore.SaveRunAsync(new ReviewRun(selection.RunId, new("o", "p", "r", 1), selection.HeadSha,
            ReviewKind.Full, old, old.AddMinutes(1), false, []), Ct);
        var saved = await store.CreateFixContinuationAsync(selection, Ct);
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "thread-23",
            new(FixContinuationStatus.BudgetDeferred, 23, null, null, "fix budget exhausted"), Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        var reopened = (await store.GetFixContinuationAsync(selection.RunId, Ct))!;
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(reopened));
        Assert.Equal(10, (int)reopened.Progress[1].Status);
        Assert.Equal(9, (int)FixContinuationStatus.CommitPreparing);
        Assert.False(reopened.IsComplete);
        Assert.Equal(0, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Equal(saved.Revision, (await store.CreateFixContinuationAsync(selection, Ct)).Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
            saved.Revision - 1, "thread-23", saved.Progress[1], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
            saved.Revision, "thread-23", saved.Progress[1] with { ThreadId = 24 }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
            saved.Revision, "thread-23", saved.Progress[1] with { Status = FixContinuationStatus.Skipped }, Ct));
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "thread-23",
            saved.Progress[1] with { Status = FixContinuationStatus.Selected, Outcome = null }, Ct);
        Assert.Equal(selection.Items[1], saved.Selection.Items[1]);
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "thread-23",
            saved.Progress[1] with { Status = FixContinuationStatus.BudgetDeferred, Outcome = "fix budget exhausted" }, Ct);
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "finding-key",
            new(FixContinuationStatus.CommitPreparing, 42, null, null, null), Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
            saved.Revision, "thread-23", saved.Progress[1] with { Status = FixContinuationStatus.Skipped }, Ct));
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "finding-key",
            new(FixContinuationStatus.PublicationReady, 42, new("reply", new("a.cs", 3, 3), "finding-key"), "commit", null), Ct);
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "thread-23",
            saved.Progress[1] with { Status = FixContinuationStatus.Skipped }, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
            saved.Revision, "thread-23", saved.Progress[1] with { Status = FixContinuationStatus.Selected, Outcome = null }, Ct));
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "finding-key",
            saved.Progress[0] with { Status = FixContinuationStatus.PushNotAttempted, NotAttempted = new("not attempted") }, Ct);
        saved = await store.AdvanceFixContinuationAsync(selection.RunId, saved.Revision, "finding-key",
            saved.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "not attempted reply confirmed" }, Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        Assert.True((await store.GetFixContinuationAsync(selection.RunId, Ct))!.IsComplete);
        Assert.Equal(1, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Null(await store.GetFixContinuationAsync(selection.RunId, Ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reopened_accepted_suggestion_spends_budget_before_remaining_command(bool fake, bool completed)
    {
        var store = await Store(fake);
        var pr = new PrKey("org", "project", "repo", 1);
        var selected = Selection() with { HeadSha = "head-sha", Pr = pr };
        selected = selected with { Policy = selected.Policy with { MaxAppliedFixes = 1 } };
        var saved = await store.CreateFixContinuationAsync(selected, Ct);
        saved = await store.AdvanceFixContinuationAsync(selected.RunId, saved.Revision, "finding-key",
            new(FixContinuationStatus.PublicationReady, 42, new("saved", new("a.cs", 3, 3), "finding-key"), null, null), Ct);
        if (completed)
            saved = await store.AdvanceFixContinuationAsync(selected.RunId, saved.Revision, "finding-key",
                saved.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "published" }, Ct);
        await store.AdvanceFixContinuationAsync(selected.RunId, saved.Revision, "thread-23", saved.Progress[1] with { ThreadId = 23 }, Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit), new("b.cs", ChangedFileType.Edit)],
            Threads = [new(23, null, ReviewThreadStatus.Active, [], new("b.cs", 7, 9))] };
        var git = new FakeGitOps { LocalHeadSha = "head-sha" };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("exhausted work must not invoke agent") };
        var root = _Path + ".workspace";
        try
        {
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using var checkout = await pool.AcquirePrivateAsync(selected.RunId, "repo", "clone", "base", "head-sha", Ct);
            await File.WriteAllTextAsync(Path.Combine(checkout.Path, "a.cs"), "original", Ct);
            await File.WriteAllTextAsync(Path.Combine(checkout.Path, "b.cs"), "original", Ct);
            var boundary = new FixCheckpointBoundary(store, source, git, new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
            Assert.Empty(await boundary.PrepareAsync(pr, selected.RunId, checkout, () => true, Ct));
            var result = (await store.GetFixContinuationAsync(selected.RunId, Ct))!;
            Assert.Equal("fix budget exhausted", result.Progress[1].Outcome);
            Assert.Equal(selected.Items[1], result.Selection.Items[1]);
            Assert.Equal(saved.Progress[0].Publication, result.Progress[0].Publication);
            Assert.Equal(0, chat.Calls);
            Assert.Equal("original", await File.ReadAllTextAsync(Path.Combine(checkout.Path, "b.cs"), Ct));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Selection_and_rendered_publication_roundtrip_and_execution_completion_is_independent(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        selected = selected with { Policy = selected.Policy with { MaxAppliedFixes = 1 } };
        Assert.Null(await store.GetFixContinuationAsync(selected.RunId, Ct));
        var saved = await store.CreateFixContinuationAsync(selected, Ct);
        Assert.Equal(0, saved.Revision);
        Assert.False(saved.IsComplete);
        var publication = new FixPublicationIntent("durable suggestion body", new("a.cs", 3, 3), "finding-key");
        saved = await store.AdvanceFixContinuationAsync(selected.RunId, saved.Revision, "finding-key",
            new(FixContinuationStatus.PublicationReady, 42, publication, null, null), Ct);
        await ((IRunExecutionStore)store).FinalizeExecutionAsync(selected.RunId, DateTimeOffset.UtcNow, Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        var reopened = Assert.IsType<FixContinuation>(await store.GetFixContinuationAsync(selected.RunId, Ct));
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(reopened));
        Assert.Equal(selected.Items[1].Command, reopened.Selection.Items[1].Command);
        Assert.Equal(selected.Items[1].SourceCommentAt, reopened.Selection.Items[1].SourceCommentAt);
        Assert.Equal(selected.Items[0].Proposal, reopened.Selection.Items[0].Proposal);
        Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(selected.RunId, Ct));
        Assert.False(reopened.IsComplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creation_is_idempotent_but_identity_policy_and_stale_progress_conflict(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        var first = await store.CreateFixContinuationAsync(selected, Ct);
        Assert.Equal(0, (await store.CreateFixContinuationAsync(selected with { Items = selected.Items.ToImmutableArray() }, Ct)).Revision);
        foreach (var changed in new[] { selected with { HeadSha = "other" },
            selected with { Pr = new("other", "project", "repo", 1) },
            selected with { Policy = selected.Policy with { FixPassMaxIterations = 9 } },
            selected with { Policy = selected.Policy with { MaxAppliedFixes = 1 } },
            selected with { Items = [selected.Items[0]] } })
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateFixContinuationAsync(changed, Ct));
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 4,
            new("body", new("a.cs", 3, 3), "finding-key"), null, null);
        var next = await store.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", ready, Ct);
        Assert.Equal(1, next.Revision);
        Assert.Equal(1, (await store.CreateFixContinuationAsync(selected, Ct)).Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", ready, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 1, "finding-key", ready with { ThreadId = 5 }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 1, "finding-key", ready with { Publication = ready.Publication! with { Body = "changed" } }, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 1, "finding-key", new(FixContinuationStatus.Selected, null, null, null, null), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 1, "missing", ready, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(Guid.NewGuid(), 0, "finding-key", ready, Ct));
        next = await store.AdvanceFixContinuationAsync(selected.RunId, 1, "finding-key", ready with { Status = FixContinuationStatus.Completed, Outcome = "suggested" }, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 2, "finding-key", ready, Ct));
        next = await store.AdvanceFixContinuationAsync(selected.RunId, 2, "thread-23", new(FixContinuationStatus.Skipped, null, null, null, "not applicable"), Ct);
        Assert.True(next.IsComplete);
        Assert.Equal(JsonSerializer.Serialize(first.Selection), JsonSerializer.Serialize(selected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Legacy_absent_budget_defaults_and_creation_remains_semantically_idempotent(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        var raw = JsonSerializer.Serialize(selected).Replace(",\"MaxAppliedFixes\":50", "", StringComparison.Ordinal);
        Assert.DoesNotContain("MaxAppliedFixes", raw, StringComparison.Ordinal);
        var legacy = JsonSerializer.Deserialize<FixContinuationSelection>(raw)!;
        Assert.Equal(50, legacy.Policy.MaxAppliedFixes);
        await store.CreateFixContinuationAsync(legacy, Ct);
        if (!fake)
        {
            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync(Ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE FixContinuations SET SelectionJson = $selection WHERE RunId = $run";
            command.Parameters.AddWithValue("$selection", raw);
            command.Parameters.AddWithValue("$run", selected.RunId.ToString("D"));
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
            store = new SqliteFindingStore(ConnectionString);
        }
        var saved = await store.CreateFixContinuationAsync(selected, Ct);
        Assert.Equal(50, saved.Selection.Policy.MaxAppliedFixes);
        Assert.Equal(0, saved.Revision);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateFixContinuationAsync(selected with
        { Policy = selected.Policy with { MaxAppliedFixes = 1 } }, Ct));
        foreach (var budget in new[] { 0, 51 })
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateFixContinuationAsync(selected with
            { RunId = Guid.NewGuid(), Policy = selected.Policy with { MaxAppliedFixes = budget } }, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pruning_keeps_pending_run_context_and_removes_completed_checkpoint_with_history(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        var findingStore = (IFindingStore)store;
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        var finding = new StoredFinding("finding-key", "rule", "high", "title", "a.cs", 3, null);
        var run = new ReviewRun(selected.RunId, new("o", "p", "r", 1), selected.HeadSha, ReviewKind.Full, old, old.AddMinutes(1), false, [finding]);
        await findingStore.SaveRunAsync(run, Ct);
        await store.CreateFixContinuationAsync(selected, Ct);
        await ((IRunExecutionStore)store).FinalizeExecutionAsync(selected.RunId, old, Ct);
        Assert.Equal(0, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Equal(finding.DedupeKey, Assert.Single((await findingStore.GetRunAsync(selected.RunId, Ct))!.Findings).DedupeKey);
        await store.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", new(FixContinuationStatus.Skipped, null, null, null, "no change"), Ct);
        await store.AdvanceFixContinuationAsync(selected.RunId, 1, "thread-23", new(FixContinuationStatus.Failed, null, null, null, "failed"), Ct);
        Assert.Equal(1, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Null(await store.GetFixContinuationAsync(selected.RunId, Ct));
        Assert.Null(await findingStore.GetRunAsync(selected.RunId, Ct));
        Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(selected.RunId, Ct));
    }

    [Theory]
    [InlineData(false, FixContinuationStatus.PublicationReady)]
    [InlineData(true, FixContinuationStatus.PublicationReady)]
    [InlineData(false, FixContinuationStatus.PushPending)]
    [InlineData(true, FixContinuationStatus.PushPending)]
    [InlineData(false, FixContinuationStatus.Pushed)]
    [InlineData(true, FixContinuationStatus.Pushed)]
    public async Task Unresolved_external_errors_cannot_make_checkpoint_or_findings_prunable(bool fake, FixContinuationStatus status)
    {
        var store = await Store(fake);
        var selection = Selection();
        selection = selection with
        {
            Items = [selection.Items[0]],
            Policy = selection.Policy with { PublishMode = AutoFixPublishMode.CommitOnHead,
                CommitAuthorName = "bot", CommitAuthorEmail = "bot@example.com" },
        };
        var findingStore = (IFindingStore)store;
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        await findingStore.SaveRunAsync(new ReviewRun(selection.RunId, new("o", "p", "r", 1), selection.HeadSha,
            ReviewKind.Full, old, old.AddMinutes(1), false,
            [new StoredFinding("finding-key", "rule", "high", "title", "a.cs", 3, null)]), Ct);
        var current = await store.CreateFixContinuationAsync(selection, Ct);
        current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
            new(FixContinuationStatus.PublicationReady, 42, new("reply", new("a.cs", 3, 3), "finding-key"), null, null), Ct);
        if (status is FixContinuationStatus.PushPending or FixContinuationStatus.Pushed)
            current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
                current.Progress[0] with { Status = FixContinuationStatus.PushPending, CommitSha = "commit" }, Ct);
        if (status == FixContinuationStatus.Pushed)
            current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
                current.Progress[0] with { Status = FixContinuationStatus.Pushed }, Ct);

        foreach (var terminal in new[] { FixContinuationStatus.Failed, FixContinuationStatus.Skipped })
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selection.RunId,
                current.Revision, "finding-key", current.Progress[0] with { Status = terminal, Outcome = "external error" }, Ct));
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        var reopened = (await store.GetFixContinuationAsync(selection.RunId, Ct))!;
        Assert.Equal(current.Revision, reopened.Revision);
        Assert.Equal(status, reopened.Progress[0].Status);
        Assert.False(reopened.IsComplete);
        Assert.Equal(0, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Equal("finding-key", Assert.Single((await findingStore.GetRunAsync(selection.RunId, Ct))!.Findings).DedupeKey);

        if (status == FixContinuationStatus.PublicationReady)
            reopened = await store.AdvanceFixContinuationAsync(selection.RunId, reopened.Revision, "finding-key",
                reopened.Progress[0] with { Status = FixContinuationStatus.PushPending, CommitSha = "commit" }, Ct);
        if (status != FixContinuationStatus.Pushed)
            reopened = await store.AdvanceFixContinuationAsync(selection.RunId, reopened.Revision, "finding-key",
                reopened.Progress[0] with { Status = FixContinuationStatus.Pushed }, Ct);
        reopened = await store.AdvanceFixContinuationAsync(selection.RunId, reopened.Revision, "finding-key",
            reopened.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "push and reply confirmed" }, Ct);
        Assert.True(reopened.IsComplete);
        Assert.Equal(1, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Null(await store.GetFixContinuationAsync(selection.RunId, Ct));
        Assert.Null(await findingStore.GetRunAsync(selection.RunId, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_policy_and_pre_push_intent_survive_restart_and_competing_writers_are_fenced(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        selected = selected with { Policy = new(AutoFixPublishMode.CommitOnHead,
            AutoFixCommitGranularity.Single, "reviewforge", "bot@example.com", 30) };
        await store.CreateFixContinuationAsync(selected, Ct);
        var ready = new FixContinuationProgress(FixContinuationStatus.PublicationReady, 42,
            new("rendered commit reply", new("a.cs", 3, 3), "finding-key"), null, null);
        var other = fake ? store : new SqliteFindingStore(ConnectionString);
        async Task<bool> Compete(IFixContinuationStore writer)
        {
            try { await writer.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", ready, Ct); return true; }
            catch (InvalidOperationException) { return false; }
        }
        var winners = await Task.WhenAll(Task.Run(() => Compete(store), Ct), Task.Run(() => Compete(other), Ct));
        Assert.Single(winners, won => won);
        await store.AdvanceFixContinuationAsync(selected.RunId, 1, "finding-key", ready with
            { Status = FixContinuationStatus.PushPending, CommitSha = "commit-sha" }, Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        var pending = (await store.GetFixContinuationAsync(selected.RunId, Ct))!;
        Assert.Equal(selected.Policy, pending.Selection.Policy);
        Assert.Equal("pinned-head", pending.Selection.HeadSha);
        Assert.Equal("commit-sha", pending.Progress[0].CommitSha);
        Assert.Equal(ready.Publication, pending.Progress[0].Publication);
        Assert.False(pending.IsComplete);
        Assert.False(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(selected.RunId, Ct));
        await store.AdvanceFixContinuationAsync(selected.RunId, 2, "finding-key", pending.Progress[0] with { Status = FixContinuationStatus.Pushed }, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.AdvanceFixContinuationAsync(selected.RunId, 2,
            "finding-key", pending.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "stale" }, Ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Definitive_nonpush_evidence_survives_restart_until_failure_reply_is_confirmed(bool fake, bool notAttempted)
    {
        var store = await Store(fake);
        var selection = Selection();
        selection = selection with
        {
            Items = [selection.Items[0]],
            Policy = selection.Policy with { PublishMode = AutoFixPublishMode.CommitOnHead,
                CommitAuthorName = "bot", CommitAuthorEmail = "bot@example.com" },
        };
        var findingStore = (IFindingStore)store;
        var old = DateTimeOffset.UtcNow.AddDays(-40);
        await findingStore.SaveRunAsync(new ReviewRun(selection.RunId, new("o", "p", "r", 1), selection.HeadSha,
            ReviewKind.Full, old, old.AddMinutes(1), false,
            [new StoredFinding("finding-key", "rule", "high", "title", "a.cs", 3, null)]), Ct);
        var current = await store.CreateFixContinuationAsync(selection, Ct);
        current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
            new(FixContinuationStatus.PublicationReady, 42, new("push rejected", new("a.cs", 3, 3), "finding-key"), null, null), Ct);
        if (!notAttempted)
            current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
                current.Progress[0] with { Status = FixContinuationStatus.PushPending, CommitSha = "local-commit" }, Ct);
        var rejection = notAttempted ? null : new FixPushRejection(selection.HeadSha, "changed-remote-head", "the pinned branch head changed; no fix was pushed");
        var noAttempt = notAttempted ? new FixPushNotAttempted("push not attempted before canonical intent") : null;
        current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
            current.Progress[0] with { Status = notAttempted ? FixContinuationStatus.PushNotAttempted : FixContinuationStatus.PushRejected,
                Rejection = rejection, NotAttempted = noAttempt }, Ct);
        if (!fake) store = new SqliteFindingStore(ConnectionString);
        current = (await store.GetFixContinuationAsync(selection.RunId, Ct))!;
        Assert.Equal(rejection, current.Progress[0].Rejection);
        Assert.Equal(noAttempt, current.Progress[0].NotAttempted);
        Assert.Equal(notAttempted ? null : "local-commit", current.Progress[0].CommitSha);
        Assert.False(current.IsComplete);
        Assert.Equal(0, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Single((await findingStore.GetRunAsync(selection.RunId, Ct))!.Findings);
        current = await store.AdvanceFixContinuationAsync(selection.RunId, current.Revision, "finding-key",
            current.Progress[0] with { Status = FixContinuationStatus.Completed, Outcome = "rejected push reply confirmed" }, Ct);
        Assert.True(current.IsComplete);
        Assert.Equal(rejection, current.Progress[0].Rejection);
        Assert.Equal(1, await findingStore.PruneAsync(DateTimeOffset.UtcNow, 0, Ct));
        Assert.Null(await store.GetFixContinuationAsync(selection.RunId, Ct));
        Assert.Null(await findingStore.GetRunAsync(selection.RunId, Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_invalid_and_cancelled_requests_never_write(bool fake)
    {
        var store = await Store(fake);
        var selected = Selection();
        foreach (var invalid in new[] { selected with { RunId = Guid.Empty }, selected with { HeadSha = "" },
            selected with { Items = [] }, selected with { Items = default },
            selected with { Items = [selected.Items[0], selected.Items[0]] },
            selected with { Policy = selected.Policy with { PublishMode = (AutoFixPublishMode)99 } },
            selected with { Policy = selected.Policy with { PublishMode = AutoFixPublishMode.CommitOnHead } },
            selected with { Items = [selected.Items[1] with { SourceCommentAt = null }] },
            selected with { Items = [selected.Items[0] with { Proposal = null }] } })
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateFixContinuationAsync(invalid, Ct));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CreateFixContinuationAsync(selected, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.GetFixContinuationAsync(selected.RunId, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", new(FixContinuationStatus.Failed, null, null, null, "failure"), cancelled.Token));
        Assert.Null(await store.GetFixContinuationAsync(selected.RunId, Ct));
    }

    [Fact]
    public async Task Corrupt_payloads_unknown_enums_and_database_failures_are_visible()
    {
        var store = await Store(false);
        var selected = Selection();
        await store.CreateFixContinuationAsync(selected, Ct);
        await using var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        foreach (var json in new[] { "{", "null", JsonSerializer.Serialize(selected with { Policy = selected.Policy with { PublishMode = (AutoFixPublishMode)99 } }) })
        {
            command.CommandText = "UPDATE FixContinuations SET SelectionJson=$json";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$json", json);
            await command.ExecuteNonQueryAsync(Ct);
            await Assert.ThrowsAnyAsync<Exception>(() => store.GetFixContinuationAsync(selected.RunId, Ct));
        }
        command.CommandText = "UPDATE FixContinuations SET SelectionJson=$json";
        command.Parameters.Clear(); command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(selected));
        await command.ExecuteNonQueryAsync(Ct);
        foreach (var progress in new[] { "null", "[]", "[{\"Status\":99}, {\"Status\":0}]" })
        {
            command.CommandText = "UPDATE FixContinuations SET ProgressJson=$json";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$json", progress);
            await command.ExecuteNonQueryAsync(Ct);
            await Assert.ThrowsAnyAsync<Exception>(() => store.GetFixContinuationAsync(selected.RunId, Ct));
        }
        command.CommandText = "UPDATE FixContinuations SET ProgressJson=$json, Completed=1";
        command.Parameters.Clear(); command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(FixContinuation.Create(selected).Progress));
        await command.ExecuteNonQueryAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetFixContinuationAsync(selected.RunId, Ct));
        command.CommandText = "DROP TABLE FixContinuations"; command.Parameters.Clear();
        await command.ExecuteNonQueryAsync(Ct);
        await Assert.ThrowsAsync<SqliteException>(() => store.CreateFixContinuationAsync(selected, Ct));
        await Assert.ThrowsAsync<SqliteException>(() => store.GetFixContinuationAsync(selected.RunId, Ct));
    }

    [Fact]
    public async Task Fake_failure_knobs_are_narrow_and_fail_closed()
    {
        var store = new FakeFindingStore(); var selected = Selection();
        store.ThrowOnFixContinuationWrite = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateFixContinuationAsync(selected, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AdvanceFixContinuationAsync(selected.RunId, 0, "finding-key", new(FixContinuationStatus.Failed, null, null, null, "failed"), Ct));
        store.ThrowOnFixContinuationWrite = false;
        await store.CreateFixContinuationAsync(selected, Ct);
        store.ThrowOnFixContinuationRead = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.GetFixContinuationAsync(selected.RunId, Ct));
    }

    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_Path + suffix);
    }
}

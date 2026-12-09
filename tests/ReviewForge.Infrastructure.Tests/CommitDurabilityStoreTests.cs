using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Resolve;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public sealed class CommitDurabilityStoreTests
{
    [Theory]
    [InlineData(true, "success")]
    [InlineData(false, "success")]
    [InlineData(true, "success-same-run")]
    [InlineData(false, "success-same-run")]
    [InlineData(true, "rollback")]
    [InlineData(false, "rollback")]
    [InlineData(true, "confirmed")]
    [InlineData(false, "confirmed")]
    [InlineData(true, "replied")]
    [InlineData(false, "replied")]
    [InlineData(true, "mismatch")]
    [InlineData(false, "mismatch")]
    [InlineData(true, "foreign")]
    [InlineData(false, "foreign")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "duplicate")]
    [InlineData(true, "attempted")]
    [InlineData(false, "attempted")]
    public async Task Rejected_resolve_batch_is_atomic_and_validates_canonical_identity(bool fake, string scenario)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var pr = new PrKey("org", "project", "repo", 1);
            var run = Guid.NewGuid();
            var created = DateTimeOffset.UtcNow.AddDays(-40);
            await store.SaveRunAsync(new(run, pr, "head", ReviewKind.Full, created, created, false, []), ct);
            var action = new ResolveAction(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.Fixed,
                "local", false, created, $"success body\n<!-- reviewforge-resolve:{run:N} -->");
            var deferred = new ResolveAction(0, run, 2, TriageVerdict.Actionable, ResolutionOutcome.Deferred,
                null, false, created, $"deferred body\n<!-- reviewforge-resolve:{run:N} -->");
            await store.SaveResolveActionsAsync(pr, run, [action, deferred], ct);
            var row = new PushedFix(0, run, scenario == "foreign" ? "checkpoint:item" : "resolve:1",
                scenario == "mismatch" ? "other" : "local", "subject", 1, false, true, false, default);
            await store.SavePushedFixesAsync(pr, run, scenario == "duplicate" ? [row, row] : [row], ct);
            if (scenario == "confirmed") await store.ConfirmPushedFixesAsync(pr, run, ct);
            if (scenario == "replied") await store.MarkPushedFixRepliedAsync(Assert.Single(await store.GetPushedFixesAsync(pr, run, ct)).Id, ct);
            if (scenario == "attempted") await store.MarkResolveActionReplyAttemptedAsync((await store.GetResolveActionsAsync(pr, [], ct))[0].Id, ct);
            if (scenario == "rollback")
            {
                if (store is FakeFindingStore memory) memory.BeforeRejectedResolveAbandon = () =>
                {
                    Assert.Equal(ResolutionOutcome.Fixed, memory.ResolveActions[0].Outcome);
                    throw new IOException("interrupted before deletion");
                };
                else
                {
                    await using var db = new Microsoft.Data.Sqlite.SqliteConnection(connection);
                    await db.OpenAsync(ct);
                    await using var command = db.CreateCommand();
                    command.CommandText = "CREATE TRIGGER reject_delete BEFORE DELETE ON PushedFixes WHEN (SELECT Outcome FROM ResolveActions WHERE ThreadId = OLD.ThreadId) = 'PushFailed' BEGIN SELECT RAISE(ABORT, 'interrupted before deletion'); END";
                    await command.ExecuteNonQueryAsync(ct);
                }
            }
            var failure = action with { Outcome = ResolutionOutcome.PushFailed, ReplyText = $"immutable failure body\n<!-- reviewforge-resolve:{run:N} -->" };
            var success = scenario.StartsWith("success", StringComparison.Ordinal);
            if (success) await store.SaveRejectedResolveActionsAsync(pr, run, [failure, deferred], ct);
            else if (scenario == "rollback")
            {
                var error = await Assert.ThrowsAnyAsync<Exception>(() => store.SaveRejectedResolveActionsAsync(pr, run, [failure, deferred], ct));
                Assert.Contains("interrupted before deletion", error.Message);
            }
            else await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveRejectedResolveActionsAsync(pr, run, [failure, deferred], ct));
            if (!fake) store = new SqliteFindingStore(connection);
            var saved = await store.GetResolveActionsAsync(pr, [], ct);
            Assert.Equal(success ? ResolutionOutcome.PushFailed : ResolutionOutcome.Fixed, saved[0].Outcome);
            Assert.Equal(success ? failure.ReplyText : action.ReplyText, saved[0].ReplyText);
            Assert.Equal(created, saved[0].CreatedAt);
            Assert.Equal("local", saved[0].CommitSha);
            Assert.Equal(deferred.ReplyText, saved[1].ReplyText);
            if (success)
            {
                Assert.Empty(await store.GetPushedFixesAsync(pr, run, ct));
                var retry = scenario == "success-same-run" ? run : Guid.NewGuid();
                var source = new FakePullRequestSource { RetainPublicationEvidence = true,
                    Threads = [new(1, null, ReviewThreadStatus.Active, []), new(2, null, ReviewThreadStatus.Active, [])] };
                var git = new FakeGitOps();
                using var ctx = new ReviewForge.Core.Pipeline.ReviewContext(pr, DateTimeOffset.UtcNow, retry)
                {
                    Fetch = new() { PullRequest = source.Pr }, Resolve = new(), PublishGuard = () => true,
                };
                source.AfterReply = (_, _) => throw new IOException("reply accepted disconnected");
                await Assert.ThrowsAsync<IOException>(() => new ReviewForge.Core.Resolve.Stages.RecoverResolveStage(source, store, git, false).ExecuteAsync(ctx, ct));
                if (!fake) store = new SqliteFindingStore(connection);
                source.AfterReply = null;
                await new ReviewForge.Core.Resolve.Stages.RecoverResolveStage(source, store, git, false).ExecuteAsync(ctx, ct);
                Assert.True(ctx.Terminated);
                Assert.Equal(saved.Select(a => a.ReplyText), source.Replies.Select(r => r.Text));
                Assert.All(await store.GetResolveActionsAsync(pr, [], ct), item => Assert.True(item.ReplyPosted));
                Assert.Empty(git.Commits);
                Assert.Empty(git.Pushes);
                Assert.False(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(retry, ct));
                Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow, 0, ct));
            }
            else Assert.NotEmpty(await store.GetPushedFixesAsync(pr, run, ct));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Checkpoint_commit_reopens_ambiguous_push_and_reply_using_only_canonical_records()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var root = path + ".work";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var store = new SqliteFindingStore(connection);
            var run = Guid.NewGuid();
            var pr = new PrKey("org", "project", "repo", 1);
            var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
            source.Threads = [new(42, "finding", ReviewThreadStatus.Active,
                [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
            var git = new FakeGitOps { LocalHeadSha = "head-sha", AfterPush = () => throw new IOException("accepted then disconnected") };
            var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("no model on recovery") };
            FixCheckpointBoundary Boundary(SqliteFindingStore storage) => new(storage, source, git,
                new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
            await store.CreateFixContinuationAsync(new(run, "head-sha",
                new(AutoFixPublishMode.CommitOnHead, AutoFixCommitGranularity.Single, "Bot", "bot@example", 2),
                [new("finding", FixOrigin.Deterministic, new("a.cs", 1, 1, "fixed", "safe"), null, null)]) { Pr = pr }, ct);
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", ct);
            await File.WriteAllTextAsync(Path.Combine(checkout.Path, "a.cs"), "old\n", ct);
            await Boundary(store).BindTargetAsync(pr, run, "finding", 42, () => true, ct);
            var prepared = await Boundary(store).PrepareAsync(pr, run, checkout, () => true, ct);
            await Assert.ThrowsAsync<IOException>(() => Boundary(store).CommitAsync(pr, run, checkout, prepared, () => true, ct));
            store = new SqliteFindingStore(connection);
            var row = Assert.Single(await store.GetPushedFixesAsync(pr, run, ct));
            Assert.False(row.Pushed);
            git.RemoteTip = "later-descendant";
            git.RemoteBranchCommits.Add(row.CommitSha);
            source.AfterReply = (_, _) => throw new IOException("reply accepted then disconnected");
            await Assert.ThrowsAsync<IOException>(() => Boundary(store).RecoverCommitsAsync(pr, run, checkout, () => true, ct));
            store = new SqliteFindingStore(connection);
            Assert.True(Assert.Single(await store.GetPushedFixesAsync(pr, run, ct)).Pushed);
            source.AfterReply = null;
            await Boundary(store).RecoverCommitsAsync(pr, run, checkout, () => true, ct);
            Assert.True((await store.GetFixContinuationAsync(run, ct))!.IsComplete);
            Assert.True(Assert.Single(await store.GetPushedFixesAsync(pr, run, ct)).ReplyPosted);
            Assert.Single(source.Replies);
            Assert.Single(git.Pushes);
            Assert.Equal(0, chat.Calls);
        }
        finally { File.Delete(path); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Prepush_checkpoint_phases_reopen_and_finish_failure_replies(int boundCommits)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var root = path + ".work";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            var store = new SqliteFindingStore(connection);
            var run = Guid.NewGuid();
            var pr = new PrKey("org", "project", "repo", 1);
            var source = new FakePullRequestSource { RetainPublicationEvidence = true };
            source.Threads = [.. Enumerable.Range(1, 2).Select(i => new ReviewThread(i, $"item{i}", ReviewThreadStatus.Active,
                [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new($"{i}.cs", 1, 1)))];
            var checkpoint = await store.CreateFixContinuationAsync(new(run, "head-sha",
                new(AutoFixPublishMode.CommitOnHead, AutoFixCommitGranularity.PerFix, "Bot", "bot@example", 2),
                [.. Enumerable.Range(1, 2).Select(i => new SelectedFixWork($"item{i}", FixOrigin.Deterministic,
                    new($"{i}.cs", 1, 1, "fixed", "safe"), null, null))]) { Pr = pr }, ct);
            // Durable crash images: preparing before first ready, partial ready, and all ready before canonical intent.
            for (var i = 0; i < 2; i++)
                checkpoint = await store.AdvanceFixContinuationAsync(run, checkpoint.Revision, $"item{i + 1}",
                    checkpoint.Progress[i] with { ThreadId = i + 1 }, ct);
            if (boundCommits == 0)
                checkpoint = await store.AdvanceFixContinuationAsync(run, checkpoint.Revision, "item1",
                    checkpoint.Progress[0] with { Status = FixContinuationStatus.CommitPreparing }, ct);
            for (var i = 0; i < boundCommits; i++)
                checkpoint = await store.AdvanceFixContinuationAsync(run, checkpoint.Revision, $"item{i + 1}",
                    checkpoint.Progress[i] with { Status = FixContinuationStatus.PublicationReady, CommitSha = $"local{i}",
                        Publication = new("immutable success intent", new($"{i + 1}.cs", 1, 1), $"item{i + 1}") }, ct);
            store = new SqliteFindingStore(connection);
            var git = new FakeGitOps();
            var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("no model on recovery") };
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", ct);
            FixCheckpointBoundary Boundary() => new(store, source, git,
                new NativeReviewAgent(new FakeChatClientFactory(chat)), new ContextStore());
            source.AfterReply = (_, _) => throw new IOException("accepted then disconnected");
            await Assert.ThrowsAsync<IOException>(() => Boundary().RecoverCommitsAsync(pr, run, checkout, () => true, ct));
            store = new SqliteFindingStore(connection);
            checkpoint = (await store.GetFixContinuationAsync(run, ct))!;
            Assert.False(checkpoint.IsComplete);
            Assert.All(checkpoint.Progress, progress => Assert.NotNull(progress.NotAttempted));
            source.AfterReply = null;
            await Boundary().RecoverCommitsAsync(pr, run, checkout, () => true, ct);
            checkpoint = (await new SqliteFindingStore(connection).GetFixContinuationAsync(run, ct))!;
            Assert.True(checkpoint.IsComplete);
            Assert.Equal(boundCommits, checkpoint.Progress.Count(progress => progress.CommitSha is not null));
            Assert.All(source.Replies, reply => Assert.Contains("not attempted", reply.Text));
            Assert.Equal(2, source.Replies.Count);
            Assert.Empty(git.Commits);
            Assert.Empty(git.Pushes);
            Assert.Equal(0, chat.Calls);
        }
        finally { File.Delete(path); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fresh_selected_checkpoint_reopens_unchanged_and_is_preparable(bool fake)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var root = path + ".work";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var run = Guid.NewGuid();
            var pr = new PrKey("org", "project", "repo", 1);
            var source = new FakePullRequestSource { RetainPublicationEvidence = true,
                ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
            source.Threads = [new(1, "item", ReviewThreadStatus.Active,
                [new(source.User.Id, "bot", true, "finding", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
            var checkpoints = (IFixContinuationStore)store;
            var checkpoint = await checkpoints.CreateFixContinuationAsync(new(run, "head-sha",
                new(AutoFixPublishMode.CommitOnHead, AutoFixCommitGranularity.Single, "Bot", "bot@example", 2),
                [new("item", FixOrigin.Deterministic, new("a.cs", 1, 1, "fixed", "safe"), null, null)]) { Pr = pr }, ct);
            checkpoint = await checkpoints.AdvanceFixContinuationAsync(run, 0, "item", checkpoint.Progress[0] with { ThreadId = 1 }, ct);
            if (!fake) store = new SqliteFindingStore(connection);
            var git = new FakeGitOps { LocalHeadSha = "head-sha" };
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using var checkout = await pool.AcquirePrivateAsync(run, "repo", "clone", "base", "head-sha", ct);
            Directory.CreateDirectory(checkout.Path);
            File.WriteAllText(Path.Combine(checkout.Path, "a.cs"), "old\n");
            var boundary = new FixCheckpointBoundary((IFixContinuationStore)store, source, git,
                new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient())), new ContextStore());
            await boundary.RecoverCommitsAsync(pr, run, checkout, () => true, ct);
            var reopened = (await ((IFixContinuationStore)store).GetFixContinuationAsync(run, ct))!;
            Assert.Equal(checkpoint.Revision, reopened.Revision);
            Assert.Equal(checkpoint.Progress[0], reopened.Progress[0]);
            Assert.Empty(source.Replies);
            var prepared = await boundary.PrepareAsync(pr, run, checkout, () => true, ct);
            Assert.Single(prepared);
            await boundary.CommitAsync(pr, run, checkout, prepared, () => true, ct);
            Assert.Single(git.Commits);
            Assert.Single(git.Pushes);
        }
        finally { File.Delete(path); if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Ordinary_no_intent_crash_reopens_and_recovers_original_failure_reply(bool fake)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var run = Guid.NewGuid();
            var pr = new PrKey("org", "project", "repo", 1);
            await store.SaveResolveActionsAsync(pr, run, [new(0, run, 1, TriageVerdict.Actionable,
                ResolutionOutcome.Fixed, "local", false, DateTimeOffset.UtcNow,
                $"success body\n<!-- reviewforge-resolve:{run:N} -->")], ct);
            if (!fake) store = new SqliteFindingStore(connection);
            var source = new FakePullRequestSource { RetainPublicationEvidence = true,
                Threads = [new(1, null, ReviewThreadStatus.Active, [])] };
            var git = new FakeGitOps();
            using var ctx = new ReviewForge.Core.Pipeline.ReviewContext(pr, DateTimeOffset.UtcNow, Guid.NewGuid())
            {
                Fetch = new() { PullRequest = source.Pr }, Resolve = new(), PublishGuard = () => true,
            };
            var stage = new ReviewForge.Core.Resolve.Stages.RecoverResolveStage(source, store, git, false);
            source.AfterReply = (_, _) => throw new IOException("accepted disconnected");
            await Assert.ThrowsAsync<IOException>(() => stage.ExecuteAsync(ctx, ct));
            var action = Assert.Single(await store.GetResolveActionsAsync(pr, [], ct));
            Assert.Equal(run, action.RunId);
            Assert.Equal("local", action.CommitSha);
            Assert.Equal(ResolutionOutcome.PushFailed, action.Outcome);
            Assert.True(action.ReplyAttempted);
            if (!fake) store = new SqliteFindingStore(connection);
            source.AfterReply = null;
            await new ReviewForge.Core.Resolve.Stages.RecoverResolveStage(source, store, git, false).ExecuteAsync(ctx, ct);
            Assert.True(ctx.Terminated);
            Assert.True(Assert.Single(await store.GetResolveActionsAsync(pr, [], ct)).ReplyPosted);
            Assert.Single(source.Replies);
            Assert.Empty(git.Commits);
            Assert.Empty(git.Pushes);
            Assert.Null(await store.GetRunAsync(ctx.RunId, ct));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resolve_reply_attempt_reopens_monotonically_and_freezes_body(bool fake)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        var ct = TestContext.Current.CancellationToken;
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var pr = new PrKey("org", "project", "repo", 1);
            var run = Guid.NewGuid();
            var action = new ResolveAction(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.PushFailed, "local", false, DateTimeOffset.UtcNow, "complete immutable body");
            await store.SaveResolveActionsAsync(pr, run, [action], ct);
            action = Assert.Single(await store.GetResolveActionsAsync(pr, [], ct));
            await store.MarkResolveActionReplyAttemptedAsync(action.Id, ct);
            if (!fake) store = new SqliteFindingStore(connection);
            Assert.True(Assert.Single(await store.GetResolveActionsAsync(pr, [], ct)).ReplyAttempted);
            await store.SaveResolveActionsAsync(pr, run, [action], ct);
            Assert.True(Assert.Single(await store.GetResolveActionsAsync(pr, [], ct)).ReplyAttempted);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveResolveActionsAsync(pr, run, [action with { ReplyText = "replacement" }], ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveResolveActionsAsync(pr, Guid.NewGuid(), [action], ct));
            await store.MarkResolveActionRepliedAsync(action.Id, ct);
            await store.SaveResolveActionsAsync(pr, run, [action], ct);
            Assert.True(Assert.Single(await store.GetResolveActionsAsync(pr, [], ct)).ReplyPosted);
            var nextRun = Guid.NewGuid();
            await store.SaveResolveActionsAsync(pr, nextRun, [action with { ReplyText = "next" }], ct);
            var next = Assert.Single(await store.GetResolveActionsAsync(pr, [], ct));
            Assert.False(next.ReplyAttempted);
            Assert.Equal(nextRun, next.RunId);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkResolveActionReplyAttemptedAsync(-1, ct));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pending_canonical_rows_survive_pruning_and_per_run_read_includes_replied(bool fake)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(TestContext.Current.CancellationToken);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var pr = new PrKey("org", "project", "repo", 1);
            var run = Guid.NewGuid();
            await store.SaveRunAsync(new(run, pr, "head", ReviewKind.Full, DateTimeOffset.UtcNow.AddDays(-40), DateTimeOffset.UtcNow.AddDays(-39), false, []), TestContext.Current.CancellationToken);
            await store.SavePushedFixesAsync(pr, run, [new(0, run, "resolve:1", "sha", "subject", 1, false, true, false, default)], TestContext.Current.CancellationToken);
            Assert.Empty(await store.GetPushedFixesAsync(pr with { PrId = 2 }, run, TestContext.Current.CancellationToken));
            Assert.Equal(0, await store.PruneAsync(DateTimeOffset.UtcNow, 0, TestContext.Current.CancellationToken));
            Assert.Single(await store.GetPushedFixesAsync(pr, run, TestContext.Current.CancellationToken));
            await store.ConfirmPushedFixesAsync(pr, run, TestContext.Current.CancellationToken);
            Assert.Equal(0, await store.PruneAsync(DateTimeOffset.UtcNow, 0, TestContext.Current.CancellationToken));
            var row = Assert.Single(await store.GetPushedFixesAsync(pr, run, TestContext.Current.CancellationToken));
            await store.MarkPushedFixRepliedAsync(row.Id, TestContext.Current.CancellationToken);
            Assert.True(Assert.Single(await store.GetPushedFixesAsync(pr, run, TestContext.Current.CancellationToken)).ReplyPosted);
            Assert.Equal(1, await store.PruneAsync(DateTimeOffset.UtcNow, 0, TestContext.Current.CancellationToken));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Another_run_cannot_overwrite_unreplied_resolve_action(bool fake)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var connection = $"Data Source={path};Pooling=False";
        try
        {
            if (!fake) await new SqliteDatabaseInitializer(connection).InitializeAsync(TestContext.Current.CancellationToken);
            IFindingStore store = fake ? new FakeFindingStore() : new SqliteFindingStore(connection);
            var pr = new PrKey("org", "project", "repo", 1);
            var run = Guid.NewGuid();
            var action = new ResolveAction(0, run, 1, TriageVerdict.Actionable, ResolutionOutcome.Fixed, "sha", false, DateTimeOffset.UtcNow, "complete body");
            await store.SaveResolveActionsAsync(pr, run, [action], TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveResolveActionsAsync(pr, Guid.NewGuid(), [action], TestContext.Current.CancellationToken));
            Assert.Equal(run, Assert.Single(await store.GetResolveActionsAsync(pr, [], TestContext.Current.CancellationToken)).RunId);
        }
        finally { File.Delete(path); }
    }
}

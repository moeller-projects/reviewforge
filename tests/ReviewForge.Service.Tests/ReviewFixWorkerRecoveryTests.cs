using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ReviewFixWorkerRecoveryTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "routing-worker-" + Guid.NewGuid().ToString("N"));
    private static readonly PrKey Key = new("o", "p", "r", 1);
    public ReviewFixWorkerRecoveryTests() => Directory.CreateDirectory(Path.Combine(_Root, "findings"));
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(AutoFixPublishMode.Suggestion, false)]
    [InlineData(AutoFixPublishMode.CommitOnHead, false)]
    [InlineData(AutoFixPublishMode.Suggestion, true)]
    [InlineData(AutoFixPublishMode.CommitOnHead, true)]
    public async Task Retired_unattempted_source_skips_only_its_fix_and_worker_reclaim_finishes(AutoFixPublishMode mode, bool sibling)
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "retired.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = new SqliteFindingStore(connection);
        const string content = "var stаte = 1;\n";
        const string rule = "homoglyph/mixed-script-identifier";
        var key = ReviewForge.Core.Analysis.DedupeKey.Compute(rule, "a.cs", content.TrimEnd());
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = sibling ? [new("a.cs", ChangedFileType.Edit), new("b.cs", ChangedFileType.Edit)] : [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(9, key, ReviewThreadStatus.Active,
            [new(source.User.Id, "bot", true, "older owned report", DateTimeOffset.UtcNow)], new("a.cs", 3, 3))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha",
            Diff = string.Concat((sibling ? new[] { "a.cs", "b.cs" } : new[] { "a.cs" }).Select(file =>
                $"diff --git a/{file} b/{file}\n--- a/{file}\n+++ b/{file}\n@@ -0,0 +1 @@\n+" + content)),
            AfterCheckout = path => { File.WriteAllText(Path.Combine(path, "a.cs"), content); if (sibling) File.WriteAllText(Path.Combine(path, "b.cs"), content); } };
        var replies = new List<Microsoft.Extensions.AI.ChatResponse> {
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.Text(JsonSerializer.Serialize(new { key, status = "NoMatch", threadIds = Array.Empty<int>(), reason = "New impact" })) };
        if (sibling) replies.Add(ScriptedChatClient.Text(JsonSerializer.Serialize(new {
            key = ReviewForge.Core.Analysis.DedupeKey.Compute(rule, "b.cs", content.TrimEnd()), status = "NoMatch", threadIds = Array.Empty<int>(), reason = "Separate file" })));
        var chat = new ScriptedChatClient(replies.ToArray());
        var options = new AutoFixOptions { Enabled = true, AllowAllRules = true, AllowedAuthors = [source.Pr.CreatorId],
            PublishMode = mode, CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" };
        var fixers = new[] { new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer(rule) };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options, findingFixers: fixers);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); var queue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        source.BeforeGetThreads = () => {
            var row = store.GetRunAsync(request.RunId, ct).GetAwaiter().GetResult()?.Findings.SingleOrDefault(f => f.DedupeKey == key);
            if (row?.PublicationIntent is null) return;
            source.BeforeGetThreads = null; source.Threads.RemoveAll(t => t.Id == 9);
        };
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
        {
            chat.BeforeResponse = calls => {
                if (calls != 1) return;
                chat.Reset(ctx.Validation.AcceptedFindings.Select(f => ScriptedChatClient.Text(JsonSerializer.Serialize(
                    new { key = f.DedupeKey, status = "NoMatch", threadIds = Array.Empty<int>(), reason = "New impact" }))).ToArray());
            };
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
            Assert.Contains("Source findings pending", failure.Message);
        }
        chat.BeforeResponse = null;
        var retired = (await store.GetRunAsync(request.RunId, ct))!.Findings.Single(f => f.DedupeKey == key);
        Assert.NotNull(retired.PublicationRetiredReason); Assert.False(retired.PublicationAttempted); Assert.False(retired.Published);
        Assert.Equal(1 + (sibling ? 1 : 0), (await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct))!.Selection.Items.Length);
        var calls = chat.Calls;
        chat.ThrowOnResponse = new InvalidOperationException("reclaim must not replay a model"); chat.ThrowOnResponseAfterCalls = 0;
        time.Advance(TimeSpan.FromMinutes(11)); store = new SqliteFindingStore(connection);
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options, findingFixers: fixers);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker, builder,
            claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try {
            for (var i = 0; i < 300 && (await queue.GetPendingAsync([Key], ct)).Count != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([Key], ct));
            Assert.True(await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(request.RunId, ct));
            var envelope = (await store.GetSourcePublicationAsync(request.RunId, ct))!;
            Assert.True(envelope.IsComplete);
            Assert.Contains($"fixes planned/pending continuation: {(sibling ? 1 : 0)}", envelope.Progress.SummaryBody);
            var checkpoint = (await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct))!;
            Assert.True(checkpoint.IsComplete);
            var skipped = checkpoint.Progress[checkpoint.Selection.Items.IndexOf(checkpoint.Selection.Items.Single(i => i.Key == key))];
            Assert.Equal(FixContinuationStatus.Skipped, skipped.Status); Assert.Null(skipped.ThreadId);
            Assert.Contains(retired.PublicationRetiredReason, skipped.Outcome);
            Assert.Equal(sibling ? 1 : 0, source.PostedFindings.Count);
            Assert.DoesNotContain(source.PostedSuggestions, p => p.Anchor.FilePath == "a.cs");
            Assert.Equal(sibling && mode == AutoFixPublishMode.Suggestion ? 1 : 0, source.PostedSuggestions.Count);
            Assert.Equal(sibling && mode == AutoFixPublishMode.CommitOnHead ? 1 : 0, git.Pushes.Count);
            Assert.Equal(calls, chat.Calls);
        }
        finally { await worker.StopAsync(ct); }
    }

    [Fact]
    public async Task Diagnostic_failure_after_fulfilled_output_does_not_replace_source_or_withhold_completion_marker()
    {
        var ct = TestContext.Current.CancellationToken; var store = new FakeFindingStore();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+old\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        string? original = null;
        store.AfterFixContinuationAdvance = checkpoint =>
        {
            if (!checkpoint.IsComplete) return;
            original = JsonSerializer.Serialize(Assert.Single(store.Runs));
            store.ThrowOnDiagnosticsUpdate = new IOException("optional journal unavailable");
        };
        var acked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new InMemoryReviewQueue { OnAcknowledge = _ => acked.TrySetResult() };
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow); queue.TryEnqueue(request);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker, builder,
            claims, store, NullLogger<ReviewWorker>.Instance);
        await worker.StartAsync(ct);
        try { await acked.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); }
        finally { await worker.StopAsync(ct); }
        Assert.NotNull(original); Assert.Equal(original, JsonSerializer.Serialize(Assert.Single(store.Runs)));
        Assert.Equal(RunState.Failed, tracker.Get(request.RunId)!.State);
        Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
        Assert.True((await store.GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        Assert.Single(source.Replies); Assert.Equal(2, chat.Calls); Assert.Equal(0, claims.ActiveCount);
    }

    [Fact]
    public async Task Fulfilled_checkpoint_before_marker_is_finalized_without_reclaiming_a_newer_PR_claim()
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "fulfilled.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        var store = new FakeFindingStore(); var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+old\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); var queue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        Assert.True((await store.GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        Assert.False(await store.IsExecutionFinalizedAsync(request.RunId, ct));
        chat.ThrowOnResponse = new InvalidOperationException("no model on fulfilled reclaim"); chat.ThrowOnResponseAfterCalls = 0;
        time.Advance(TimeSpan.FromMinutes(11));
        var claims = new InFlightClaims(); var newer = Guid.NewGuid(); claims.TryClaim(Key, newer, out _);
        var tracker = new RunTracker();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker, builder,
            claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && (await queue.GetPendingAsync([Key], ct)).Count != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([Key], ct));
            Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
            Assert.Equal(RunState.Completed, tracker.Get(request.RunId)!.State);
            Assert.True(claims.IsHeldBy(Key, newer)); Assert.Equal(2, chat.Calls); Assert.Single(source.Replies);
        }
        finally { await worker.StopAsync(ct); claims.Release(Key, newer); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Suggestion_output_recovery_needs_no_editing_checkout_or_model(bool command, bool headMoved)
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "suggestions.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = new SqliteFindingStore(connection);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true, ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var original = command ? "old\n" : "var stаte = 1;\n";
        if (command) source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + original,
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), original) };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "a.cs",
                ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = ReviewForge.Core.Analysis.HashLine.Of("old"), ["replacement"] = "new" } } })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Changed old" })));
        var options = new AutoFixOptions { Enabled = true, AllowAllRules = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] };
        var fixers = new[] { new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options, findingFixers: fixers);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); var queue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(queue.TryEnqueue(request).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        source.AfterSuggestionPost = () => throw new IOException("accepted, disconnected");
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
        source.AfterSuggestionPost = null;
        if (headMoved) source.Pr = source.Pr with { SourceCommitSha = "suggestion-applied-on-host" };
        git.AfterCheckout = _ => throw new InvalidOperationException("recovery must not prepare an editing checkout");
        chat.ThrowOnResponse = new InvalidOperationException("recovery must not call a model"); chat.ThrowOnResponseAfterCalls = 0;
        time.Advance(TimeSpan.FromMinutes(11)); store = new SqliteFindingStore(connection);
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options, findingFixers: fixers);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker, builder,
            claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && tracker.Get(request.RunId)?.State is not (RunState.Completed or RunState.Failed); i++) await Task.Delay(10, ct);
            for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([Key], ct));
            Assert.Equal(RunState.Completed, tracker.Get(request.RunId)!.State);
        }
        finally { await worker.StopAsync(ct); }
        Assert.Single(source.PostedSuggestions); Assert.Single(source.Replies);
        Assert.Equal(command ? 3 : 1, chat.Calls); Assert.Empty(git.Commits);
    }

    [Fact]
    public async Task New_requests_cannot_overwrite_pending_output_and_the_original_is_reclaimable_after_claim_release()
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "arbitration.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        var store = new FakeFindingStore(); var source = new FakePullRequestSource { RetainPublicationEvidence = false,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+old\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var original = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); var queue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(queue.TryEnqueue(original).Accepted);
        await using (var claimed = queue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        using (var ctx = new ReviewContext(Key, original.EnqueuedAt, original.RunId) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, original, ctx).RunAsync(ctx, ct));
        source.AfterReply = null; chat.ThrowOnResponse = new InvalidOperationException("no new model work");
        var next = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); var claims = new InFlightClaims();
        Assert.True(claims.TryClaim(Key, next.RunId, out _)); Assert.True(queue.TryEnqueue(next).Accepted);
        var tracker = new RunTracker();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && tracker.Get(next.RunId)?.State != RunState.Skipped; i++) await Task.Delay(10, ct);
            for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
            Assert.Equal(RunState.Skipped, tracker.Get(next.RunId)!.State);
            Assert.Equal(original.RunId, Assert.Single(await queue.GetPendingAsync([Key], ct)).Request.RunId);
            Assert.Equal(0, claims.ActiveCount); Assert.Single(store.Runs);
            // Delayed authoritative visibility, not a second write.
            var body = Assert.Single(source.Replies).Text;
            source.Threads[0] = source.Threads[0] with { Comments = [.. source.Threads[0].Comments,
                new(source.User.Id, source.User.DisplayName, true, body, DateTimeOffset.UtcNow)] };
            time.Advance(TimeSpan.FromMinutes(11));
            for (var i = 0; i < 300 && (await queue.GetPendingAsync([Key], ct)).Count != 0; i++)
            {
                // The idle poll may register after the large advance; drive its virtual clock too.
                time.Advance(TimeSpan.FromMilliseconds(250));
                await Task.Delay(10, ct);
            }
            Assert.Empty(await queue.GetPendingAsync([Key], ct));
            Assert.Equal(RunState.Completed, tracker.Get(original.RunId)!.State);
            Assert.Equal(2, chat.Calls); Assert.Single(source.Replies); Assert.Single(store.Runs);
        }
        finally { await worker.StopAsync(ct); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Original_claim_and_queue_lease_supervise_the_continuation_after_source_persistence(bool leaseLoss)
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var store = new FakeFindingStore(); var git = new FakeGitOps { LocalHeadSha = "head-sha",
            Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+old\n", AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })))
            { BeforeResponse = count => { if (count == 1) { entered.TrySetResult(); Assert.True(release.Wait(TimeSpan.FromSeconds(15))); } } };
        var options = new AutoFixOptions { Enabled = true, EnableThreadFixCommands = true, AllowedAuthors = [source.Pr.CreatorId] };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var acked = false;
        var queue = new InMemoryReviewQueue { OnRenewClaim = _ => { renewed.TrySetResult(); return !leaseLoss; }, OnAcknowledge = _ => acked = true };
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow()); queue.TryEnqueue(request);
        var tracker = new RunTracker(); var claims = new InFlightClaims(); claims.TryClaim(Key, request.RunId, out _);
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            var original = Assert.Single(store.Runs);
            Assert.True(original.Success);
            if (leaseLoss)
            {
                var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var registration = chat.LastResponseCancellationToken.Register(() => cancelled.TrySetResult());
                time.Advance(TimeSpan.FromMinutes(3));
                await renewed.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            else claims.Release(Key, request.RunId);
            Assert.False(acked);
            release.Set();
            for (var i = 0; i < 300 && tracker.Get(request.RunId)?.State != RunState.Failed; i++) await Task.Delay(10, ct);
            Assert.Equal(RunState.Failed, tracker.Get(request.RunId)!.State);
            await worker.StopAsync(ct);
            Assert.Equal(JsonSerializer.Serialize(original with { Diagnostics = null }),
                JsonSerializer.Serialize(Assert.Single(store.Runs) with { Diagnostics = null }));
            Assert.False(acked);
            Assert.False(await store.IsExecutionFinalizedAsync(request.RunId, ct));
            Assert.False((await store.GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
            Assert.Empty(git.Commits); Assert.Empty(source.Replies);
        }
        finally { release.Set(); await worker.StopAsync(ct); }
    }

    [Theory]
    [InlineData(false, "preparing", true)]
    [InlineData(true, "preparing", true)]
    [InlineData(false, "push", true)]
    [InlineData(true, "push", true)]
    [InlineData(false, "reply", true)]
    [InlineData(true, "reply", true)]
    [InlineData(false, "reply", false)]
    [InlineData(true, "reply", false)]
    public async Task Configured_commit_reclaim_is_ancestry_or_exact_reply_only_never_a_second_mutation(bool command, string crash, bool visible)
    {
        var ct = TestContext.Current.CancellationToken; var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "commits.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = new SqliteFindingStore(connection);
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var original = command ? "old\n" : "var stаte = 1;\n";
        if (command) source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + original,
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), original) };
        var chat = new ScriptedChatClient(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Reviewed" })),
            ScriptedChatClient.FunctionCalls(("EditFile", new Dictionary<string, object?> { ["path"] = "a.cs",
                ["edits"] = new object[] { new Dictionary<string, object?> { ["fromHash"] = ReviewForge.Core.Analysis.HashLine.Of("old"), ["replacement"] = "new" } } })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Changed old" })));
        var options = new AutoFixOptions { Enabled = true, AllowAllRules = true, EnableThreadFixCommands = true,
            AllowedAuthors = [source.Pr.CreatorId], PublishMode = AutoFixPublishMode.CommitOnHead,
            CommitAuthorName = "ReviewForge", CommitAuthorEmail = "bot@example.test" };
        var fixers = new[] { new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            resolve: new ResolveOptions { Enabled = false, VerifyCommand = ["must-not-run"] }, autoFix: options, findingFixers: fixers);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow());
        var firstQueue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(firstQueue.TryEnqueue(request).Accepted);
        await using (var claimed = firstQueue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        git.AfterPush = () =>
        {
            git.RemoteBranchCommits.Add(git.LocalHeadSha!); git.RemoteTip = "descendant-head";
            source.Pr = source.Pr with { SourceCommitSha = "descendant-head" };
            source.RetainPublicationEvidence = visible;
            if (crash == "push") throw new IOException("accepted push, disconnected");
        };
        if (crash == "preparing") git.AfterCommit = () => throw new IOException("local commit response lost before publication intent");
        source.AfterReply = (_, _) => throw new IOException("accepted reply, disconnected");
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
        var originalRun = (await store.GetRunAsync(request.RunId, ct))!;
        git.AfterCommit = null; git.AfterPush = null; source.AfterReply = null;
        chat.ThrowOnResponse = new InvalidOperationException("recovery must not call a model"); chat.ThrowOnResponseAfterCalls = 0;
        time.Advance(TimeSpan.FromMinutes(11)); store = new SqliteFindingStore(connection);
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: options, findingFixers: fixers);
        var queue = new SqliteReviewQueue(connection, clock: time); var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        var complete = crash != "reply" || visible;
        try
        {
            for (var i = 0; i < 300 && tracker.Get(request.RunId)?.State is not (RunState.Completed or RunState.Failed); i++) await Task.Delay(10, ct);
            for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
            Assert.Equal(complete ? 0 : 1, (await queue.GetPendingAsync([Key], ct)).Count);
        }
        finally { await worker.StopAsync(ct); }
        Assert.Single(git.Commits); Assert.Equal(crash == "preparing" ? 0 : 1, git.Pushes.Count); Assert.Single(source.Replies);
        Assert.Equal(command ? 3 : 1, chat.Calls);
        Assert.Equal(complete, (await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        Assert.Equal(JsonSerializer.Serialize(originalRun with { Diagnostics = null }),
            JsonSerializer.Serialize((await store.GetRunAsync(request.RunId, ct))! with { Diagnostics = null }));
        if (crash == "preparing") Assert.Empty(await store.GetPushedFixesAsync(Key, request.RunId, ct));
        else Assert.True(Assert.Single(await store.GetPushedFixesAsync(Key, request.RunId, ct)).Pushed);
    }

    [Theory]
    [InlineData("selection")]
    [InlineData("selection-automatic")]
    [InlineData("finding")]
    [InlineData("summary")]
    [InlineData("superseded")]
    public async Task Configured_worker_resumes_frozen_source_before_continuation_without_a_second_review(string crash)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "source.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        var store = new FakeFindingStore();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true,
            ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var automatic = crash is "finding" or "selection-automatic";
        var original = automatic ? "var stаte = 1;\n" : "old\n";
        if (!automatic) source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + original,
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), original) };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Source review" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
        var options = new AutoFixOptions { Enabled = true, AllowedAuthors = [source.Pr.CreatorId],
            EnableThreadFixCommands = true, AllowAllRules = true };
        var fixers = new[] { new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier") };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: options, findingFixers: fixers);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow());
        var firstQueue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(firstQueue.TryEnqueue(request).Accepted);
        await using (var claimed = firstQueue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        if (crash is "selection" or "selection-automatic" or "superseded") store.AfterFixContinuationCreate = _ => throw new IOException("saved, disconnected");
        else source.AfterPost = () => throw new IOException("accepted, disconnected");
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
        {
            if (crash == "finding")
                Assert.Contains("publication-unknown", (await Assert.ThrowsAsync<InvalidOperationException>(
                    () => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct))).Message);
            else await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
        }
        Assert.Equal(1, chat.Calls);
        source.AfterPost = null; store.AfterFixContinuationCreate = null;
        if (crash == "superseded") source.Pr = source.Pr with { SourceCommitSha = "moved" };
        if (crash == "selection-automatic")
            builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
                review: new ReviewOptions { IncludeSuggestedFix = false }, autoFix: options, findingFixers: fixers);
        time.Advance(TimeSpan.FromMinutes(11));
        var queue = new SqliteReviewQueue(connection, clock: time);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && (await queue.GetPendingAsync([Key], ct)).Count != 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([Key], ct));
        }
        finally { await worker.StopAsync(ct); }
        Assert.Equal(automatic || crash == "superseded" ? 1 : 2, chat.Calls);
        Assert.Equal(automatic ? 1 : 0, source.PostedFindings.Count);
        if (crash == "selection-automatic") Assert.Contains("Suggested fix", Assert.Single(source.PostedFindingBodies));
        Assert.True((await store.GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        Assert.Equal(crash != "superseded", Assert.Single(store.Runs).Success);
        Assert.Equal(request.EnqueuedAt, Assert.Single(store.Runs).StartedAt);
        Assert.Equal(crash == "superseded" ? RunState.Failed : RunState.Completed, tracker.Get(request.RunId)!.State);
        Assert.True(await store.IsExecutionFinalizedAsync(request.RunId, ct));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Reclaimed_worker_checks_plain_output_before_marker_and_ack_without_rerunning_review(bool sqlite, bool finalized, bool visible)
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var connection = $"Data Source={Path.Combine(_Root, "state.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { RetainPublicationEvidence = true };
        source.ChangedFiles = [new("a.cs", ChangedFileType.Edit)];
        source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new(source.Pr.CreatorId, "Creator", false, "/fixit", DateTimeOffset.UtcNow)], new("a.cs", 1, 1))];
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+old\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "old\n") };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Source review" })),
            ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Declined" })));
        var options = new AutoFixOptions { Enabled = true, AllowedAuthors = [source.Pr.CreatorId], EnableThreadFixCommands = true };
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var request = new ReviewRequest(Guid.NewGuid(), Key, time.GetUtcNow());
        var firstQueue = new SqliteReviewQueue(connection, clock: time);
        Assert.True(firstQueue.TryEnqueue(request).Accepted);
        await using (var claimed = firstQueue.ReadAllAsync(ct).GetAsyncEnumerator(ct)) Assert.True(await claimed.MoveNextAsync());
        source.AfterReply = (_, _) => throw new IOException("accepted, disconnected");
        source.RetainPublicationEvidence = visible;
        using (var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId) { PublishGuard = () => true })
            await Assert.ThrowsAsync<IOException>(() => builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct));
        var originalRun = (await store.GetRunAsync(request.RunId, ct))!;
        Assert.True(originalRun.Success);
        Assert.False((await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        if (finalized) await ((IRunExecutionStore)store).FinalizeExecutionAsync(request.RunId, time.GetUtcNow(), ct);
        var readThrough = new RunSubmissionService(firstQueue, new RunTracker(), new InFlightClaims(), store,
            time, NullLogger<RunSubmissionService>.Instance);
        Assert.Equal(RunState.Running, (await readThrough.GetStatusAsync(request.RunId, ct))!.State);
        source.AfterReply = null;
        chat.ThrowOnResponse = new InvalidOperationException("recovery must not call a model");
        chat.ThrowOnResponseAfterCalls = 0;
        time.Advance(TimeSpan.FromMinutes(11));
        if (sqlite) store = new SqliteFindingStore(connection);
        builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root, autoFix: options);
        var queue = new SqliteReviewQueue(connection, clock: time);
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, NullLogger<ReviewWorker>.Instance, time);
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 300 && tracker.Get(request.RunId)?.State is not (RunState.Completed or RunState.Failed); i++)
                await Task.Delay(10, ct);
            Assert.Equal(visible ? RunState.Completed : RunState.Failed, tracker.Get(request.RunId)!.State);
            // Wait for ownership-safe cleanup/ack after the status notification.
            for (var i = 0; i < 100 && claims.ActiveCount != 0; i++) await Task.Delay(10, ct);
            Assert.Equal(visible ? 0 : 1, (await queue.GetPendingAsync([Key], ct)).Count);
        }
        finally { await worker.StopAsync(ct); }
        Assert.Equal(2, chat.Calls);
        Assert.Single(source.Replies);
        Assert.Equal(JsonSerializer.Serialize(originalRun with { Diagnostics = null }),
            JsonSerializer.Serialize((await store.GetRunAsync(request.RunId, ct))! with { Diagnostics = null }));
        Assert.Equal(visible, (await ((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct))!.IsComplete);
        Assert.Equal(finalized || visible, await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(request.RunId, ct));
        Assert.Empty(git.Pushes);
    }
}

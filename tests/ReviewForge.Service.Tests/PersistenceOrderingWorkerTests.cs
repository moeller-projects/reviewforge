using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class PersistenceOrderingWorkerTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "persistence-order-" + Guid.NewGuid().ToString("N"));
    public PersistenceOrderingWorkerTests() => Directory.CreateDirectory(Path.Combine(_Root, "findings"));
    public void Dispose() => Directory.Delete(_Root, true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Configured_normal_data_contains_failed_verification_before_source_writes(bool sqlite)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "failed-verification.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var git = new FakeGitOps { Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+Dereference();\n",
            AfterCheckout = path => File.WriteAllText(Path.Combine(path, "a.cs"), "Dereference();\n") };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "csharp" })),
            ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?> {
                ["ruleId"] = "csharp.null-deref", ["title"] = "Full claim", ["severity"] = "high",
                ["category"] = "bug", ["description"] = "Original failed-verification claim", ["snippet"] = "Dereference();",
                ["filePath"] = "a.cs", ["startLine"] = 1 }),
                ("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })),
            ScriptedChatClient.Text("malformed verifier response"));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            verification: new() { Enabled = true }, autoFix: new() { Enabled = true });
        var request = new ReviewRequest(Guid.NewGuid(), new("o", "p", "r", 1), DateTimeOffset.UtcNow);
        var writes = 0;
        source.BeforeHostWrite = () =>
        {
            if (++writes != 1) return;
            var data = store.GetRunAsync(request.RunId, ct).GetAwaiter().GetResult()!;
            Assert.False(data.Success); Assert.Null(data.CompletedAt);
            var observation = Assert.Single(data.FindingObservations!);
            Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
            Assert.Equal(CandidateOrigin.Model, observation.Origin);
            Assert.Contains("Original failed-verification claim", observation.FindingJson);
            Assert.NotNull(observation.ValidatedLocation);
        };
        using var ctx = new ReviewForge.Core.Pipeline.ReviewContext(request.Pr, request.EnqueuedAt, request.RunId) { PublishGuard = () => true };
        await builder.Build(RunKind.Review, request, ctx).RunAsync(ctx, ct);
        Assert.True(writes > 0);
        Assert.True((await store.GetRunAsync(request.RunId, ct))!.Success);
        // Current normal publication policy is deliberately unchanged by this persistence slice.
        Assert.Equal(4, chat.Calls);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, false, false, true)]
    [InlineData(false, true, false, true)]
    public async Task Configured_worker_persists_shell_then_all_data_before_first_host_effect(bool sqlite, bool rich, bool fail, bool diagnosticFailure)
    {
        var ct = TestContext.Current.CancellationToken;
        var connection = $"Data Source={Path.Combine(_Root, "data.db")};Pooling=False";
        await new SqliteDatabaseInitializer(connection).InitializeAsync(ct);
        IFindingStore store = sqlite ? new SqliteFindingStore(connection) : new FakeFindingStore();
        if (diagnosticFailure && store is FakeFindingStore fake)
            fake.AfterRunCompletion = () => fake.ThrowOnDiagnosticsUpdate = new IOException("optional diagnostics unavailable");
        var key = new PrKey("o", "p", "r", 1);
        var request = new ReviewRequest(Guid.NewGuid(), key, DateTimeOffset.UtcNow);
        var source = new FakePullRequestSource { ChangedFiles = [new("a.cs", ChangedFileType.Edit)] };
        var content = rich ? "var stаte = 1;\n" : "var state = 1;\n";
        var sawShell = false;
        var git = new FakeGitOps { LocalHeadSha = "head-sha", Diff = "+++ b/a.cs\n@@ -1 +1 @@\n+" + content,
            AfterCheckout = path =>
            {
                var shell = store.GetRunAsync(request.RunId, ct).GetAwaiter().GetResult();
                Assert.NotNull(shell); Assert.False(shell.Success); Assert.Null(shell.CompletedAt);
                Assert.Null(shell.FindingObservations); Assert.Empty(shell.Findings); sawShell = true;
                File.WriteAllText(Path.Combine(path, "a.cs"), content);
            } };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "csharp" })),
            ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?> {
                ["ruleId"] = "csharp.null-deref", ["title"] = "Rejected candidate", ["severity"] = "high",
                ["category"] = "bug", ["description"] = "Full rejected claim", ["snippet"] = "completely_missing_identifier.Call();",
                ["filePath"] = "a.cs", ["startLine"] = 1 }),
                ("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Original narrative" })));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, new FakeChatClientFactory(chat), _Root,
            autoFix: new AutoFixOptions { Enabled = true });
        ReviewRun? beforeWrite = null;
        var writes = 0;
        source.BeforeHostWrite = () =>
        {
            if (++writes != 1) return;
            beforeWrite = store.GetRunAsync(request.RunId, ct).GetAwaiter().GetResult();
            Assert.NotNull(beforeWrite); Assert.False(beforeWrite.Success); Assert.Null(beforeWrite.CompletedAt);
            Assert.Equal(request.RunId, beforeWrite.Id); Assert.Equal("Review", beforeWrite.Pipeline);
            Assert.Equal("head-sha", beforeWrite.HeadSha); Assert.NotNull(beforeWrite.FindingObservations);
            Assert.Contains(beforeWrite.FindingObservations, o => o.Validation == FindingValidationStatus.Rejected && o.FindingJson.Contains("Full rejected claim"));
            Assert.Null(((IFixContinuationStore)store).GetFixContinuationAsync(request.RunId, ct).GetAwaiter().GetResult());
            var sourceAuthority = store.GetSourcePublicationAsync(request.RunId, ct).GetAwaiter().GetResult();
            Assert.NotNull(sourceAuthority); Assert.True(sourceAuthority.PlanFrozen);
            if (rich)
            {
                var finding = Assert.Single(beforeWrite.Findings);
                Assert.Contains("homoglyph", finding.FindingJson!);
                var observation = Assert.Single(beforeWrite.FindingObservations, o => o.Validation == FindingValidationStatus.Accepted);
                Assert.Equal(CandidateOrigin.Analyzer, observation.Origin);
                Assert.NotNull(observation.ValidatedLocation);
            }
            else Assert.Empty(beforeWrite.Findings);
            if (fail)
            {
                if (diagnosticFailure && store is FakeFindingStore failedDiagnostics)
                    failedDiagnostics.ThrowOnDiagnosticsUpdate = new IOException("optional failure diagnostics unavailable");
                throw new IOException("source unavailable before effect");
            }
        };
        Exception? hostAssertion = null;
        var inspect = source.BeforeHostWrite;
        source.BeforeHostWrite = () =>
        {
            try { inspect(); }
            catch (Exception ex) { hostAssertion = ex; throw; }
        };
        var queue = new SqliteReviewQueue(connection);
        Assert.True(queue.TryEnqueue(request).Accepted);
        var tracker = new RunTracker(); var claims = new InFlightClaims();
        var logs = new List<string>();
        using var logging = LoggerFactory.Create(b => b.AddProvider(new CollectingLoggerProvider(logs)));
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }), tracker,
            builder, claims, store, logging.CreateLogger<ReviewWorker>());
        await worker.StartAsync(ct);
        try
        {
            for (var i = 0; i < 500 && (fail ? tracker.Get(request.RunId)?.State != RunState.Failed
                : (await queue.GetPendingAsync([key], ct)).Count != 0); i++) await Task.Delay(10, ct);
            if (fail) Assert.Single(await queue.GetPendingAsync([key], ct));
            else Assert.Empty(await queue.GetPendingAsync([key], ct));
        }
        finally { await worker.StopAsync(ct); }
        Assert.True(sawShell); Assert.NotNull(beforeWrite);
        var final = await store.GetRunAsync(request.RunId, ct); Assert.NotNull(final);
        Assert.Equal(beforeWrite.StartedAt, final.StartedAt); Assert.Equal(beforeWrite.HeadSha, final.HeadSha);
        Assert.Equal(beforeWrite.FindingObservations!.Select(o => o.Id), final.FindingObservations!.Select(o => o.Id));
        Assert.True(final.Success == !fail, hostAssertion?.ToString() ?? string.Join("\n", logs));
        if (fail) Assert.Null(final.CompletedAt); else Assert.NotNull(final.CompletedAt);
        Assert.Equal(fail || diagnosticFailure ? RunState.Failed : RunState.Completed, tracker.Get(request.RunId)!.State);
        Assert.Equal(!fail, await ((IRunExecutionStore)store).IsExecutionFinalizedAsync(request.RunId, ct));
        Assert.Equal(0, claims.ActiveCount);
        if (fail)
        {
            Assert.Equal("source unavailable before effect", Assert.IsType<IOException>(hostAssertion).Message);
            if (!diagnosticFailure)
            {
                Assert.NotNull(final.Diagnostics);
                var failedStage = Assert.Single(final.Diagnostics.Stages, stage => stage.Stage == "PublishReviewSource");
                Assert.Equal("failed", failedStage.Outcome);
                Assert.Equal("stage-failed", failedStage.FailureCode);
                Assert.NotNull(failedStage.CompletedAt);
                Assert.DoesNotContain(final.Diagnostics.Stages, stage => stage.Outcome == "running");
            }
            else Assert.Contains(logs, message => message.Contains("failed to persist failure diagnostics", StringComparison.Ordinal));
            Assert.Equal(JsonSerializer.Serialize(beforeWrite.Findings), JsonSerializer.Serialize(final.Findings));
            Assert.Null(await store.GetLastCompletedRunAsync(key, ct));
            Assert.Empty(source.PostedFindings); Assert.Empty(source.GeneralComments); Assert.Empty(source.Votes);
        }
    }
}

using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Ado;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

[CollectionDefinition("ReviewForge service host")]
public sealed class ReviewForgeServiceCollectionDefinition
{
}

/// <summary>In-process host with fake ports; the real worker drains the queue. Unsealed so
/// restart-scenario fixtures (durable queue) can derive and re-point the store/queue.</summary>
public class ReviewForgeFactory : WebApplicationFactory<Program>
{
    private readonly EnvironmentVariableScope _Environment = new();
    private bool _WithoutWorkers;
    private bool _UseAutoFixStub;
    private readonly bool _UseSqliteQueue;
    private List<string>? _LogSink;

    public ReviewForgeFactory(bool useSqliteQueue = false)
    {
        _UseSqliteQueue = useSqliteQueue;
        // Minimal-hosting config must be visible before Program.cs runs — env vars are.
        _Environment.Set("Ado__OrgUrl", "https://dev.azure.com/test");
        _Environment.Set("Ado__Project", "test");
        _Environment.Set("Reasoning__Provider", "openai");
        _Environment.Set("Reasoning__Model", "test-model");
        _Environment.Set("Workspace__WorkDir", WorkDir);
        _Environment.Set("Host__WorkerCount", "2");
        _Environment.Set("Persistence__StoreConnectionString", $"Data Source={Path.Combine(WorkDir, "test.db")};Pooling=False");
        _Environment.Set(ApiKeyOptions.KeysEnvironmentVariable, "test-key-1,test-key-2");

        // Development config enables features and uses values unsuitable for isolated tests.
        _Environment.SetIfUnset("Resolve__Enabled", "false");
        _Environment.SetIfUnset("ApiDocs__Enabled", "false");
        _Environment.Set("Discovery__Creators__0", "alice");
        _Environment.Set("AutoFix__MaxFixesPerRun", "3");
    }

    public FakePullRequestSource Source { get; } = new() { MatchRequestedPrId = true };
    public FakeFindingStore Store { get; } = new();
    public FakePersistenceInitializer Persistence { get; } = new();
    public FakeGitOps Git { get; } = new();

    public ScriptedChatClient Chat { get; } = new(
        ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "all good"})));

    public string WorkDir { get; } = Path.Combine(Path.GetTempPath(), "reviewforge-svc-" + Guid.NewGuid().ToString("N"));

    public ReviewForgeFactory WithoutWorkers()
    {
        _WithoutWorkers = true;
        return this;
    }

    /// <summary>Clears configured API keys so the host boots without any — fail-closed or opt-out paths.</summary>
    public ReviewForgeFactory WithoutApiKeys()
    {
        _Environment.Set(ApiKeyOptions.KeysEnvironmentVariable, null);
        return this;
    }

    /// <summary>Captures formatted log messages into the supplied sink (for startup-log assertions).</summary>
    public ReviewForgeFactory WithLogCollector(List<string> sink)
    {
        _LogSink = sink;
        return this;
    }

    /// <summary>No keys + the explicit development opt-out, so /reviews stays reachable.</summary>
    public ReviewForgeFactory WithDevelopmentOptOut()
    {
        _Environment.Set(ApiKeyOptions.KeysEnvironmentVariable, null);
        _Environment.Set("Api__AllowUnauthenticatedForDevelopment", "true");
        return this;
    }

    public ReviewForgeFactory WithFindingVerification(bool enabled)
    {
        _Environment.Set("VerifyFindings__Enabled", enabled.ToString().ToLowerInvariant());
        return this;
    }

    /// <summary>Overrides the fixed-window submit limit for rate-limit tests.</summary>
    public ReviewForgeFactory WithSubmitLimit(int permitLimit, int windowSeconds)
    {
        _Environment.Set("Api__SubmitPermitLimit", permitLimit.ToString());
        _Environment.Set("Api__SubmitWindowSeconds", windowSeconds.ToString());
        return this;
    }

    /// <summary>Overrides the fixed-window status-poll limit for rate-limit tests.</summary>
    public ReviewForgeFactory WithStatusLimit(int permitLimit, int windowSeconds)
    {
        _Environment.Set("Api__StatusPermitLimit", permitLimit.ToString());
        _Environment.Set("Api__StatusWindowSeconds", windowSeconds.ToString());
        return this;
    }

    /// <summary>Enables suggestion orchestration with an explicit fixture fixer, not production parsing.</summary>
    public ReviewForgeFactory WithAutoFix(bool threadCommands = false, bool deterministicStub = true)
    {
        _UseAutoFixStub = deterministicStub;
        _Environment.Set("AutoFix__Enabled", "true");
        _Environment.Set("AutoFix__AllowedAuthors__0", "creator-1");
        _Environment.Set("AutoFix__AllowedRuleIds__0", "bash.unquoted-vars");
        _Environment.Set("AutoFix__AllowedRuleIds__1", "bash.set-e-missing");
        _Environment.Set(
            "AutoFix__EnableThreadFixCommands",
            threadCommands.ToString().ToLowerInvariant());

        return this;
    }

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.DefaultRequestHeaders.Add(ApiKeyOptions.HeaderName, "test-key-1");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Directory.CreateDirectory(WorkDir);
        Git.RepoDir = WorkDir;

        if (_LogSink is not null)
        {
            builder.ConfigureLogging(logging => logging.AddProvider(new CollectingLoggerProvider(_LogSink)));
        }

        builder.ConfigureServices(services =>
        {
            if (_WithoutWorkers)
            {
                services.RemoveAll<IHostedService>();
                services.AddHostedService<WorkspaceStartupTask>();
                services.AddHostedService<PersistenceStartupTask>();
            }

            if (!_UseSqliteQueue)
            {
                services.RemoveAll<IReviewQueue>();
                services.AddSingleton<InMemoryReviewQueue>();
                services.AddSingleton<IReviewQueue>(sp => sp.GetRequiredService<InMemoryReviewQueue>());
            }

            if (_UseAutoFixStub)
                services.AddSingleton<IFindingFixer>(new StubFixer("bash.unquoted-vars", new Dictionary<string, string>
                {
                    ["echo $name"] = "echo \"$name\"",
                }));

            services.RemoveAll<IPullRequestSource>();
            services.RemoveAll<IFindingStore>();
            services.RemoveAll<IPersistenceInitializer>();
            services.RemoveAll<IGitOps>();
            services.RemoveAll<IChatClientFactory>();

            services.AddSingleton<IPullRequestSource>(Source);
            services.AddSingleton<IFindingStore>(Store);
            services.AddSingleton<IPersistenceInitializer>(Persistence);
            services.AddSingleton<IGitOps>(Git);
            services.AddSingleton<IChatClientFactory>(new FakeChatClientFactory(Chat));
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _Environment.Dispose();

            if (Directory.Exists(WorkDir))
            {
                try
                {
                    Directory.Delete(WorkDir, recursive: true);
                }
                catch (IOException)
                {
                }
            }
        }
    }

    [Collection("ReviewForge service host")]
    public class ServiceTests : IAsyncLifetime
    {
        private readonly ReviewForgeFactory _Factory = new();


        public ValueTask InitializeAsync() => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            _Factory.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task<RunStatus> WaitForState(Guid runId, params RunState[] final)
        {
            var tracker = _Factory.Services.GetRequiredService<RunTracker>();
            for (var i = 0; i < 200; i++)
            {
                if (tracker.Get(runId) is { } status && final.Contains(status.State))
                {
                    return status;
                }

                await Task.Delay(50);
            }

            throw new TimeoutException($"run {runId} did not reach {string.Join("/", final)}");
        }

        [Fact]
        public void Production_registers_only_homoglyph_deterministic_fixers()
        {
            var registry = new FindingFixerRegistry(_Factory.Services.GetRequiredService<IFindingFixer[]>());
            Assert.Equal(
                ["homoglyph/confusable-keyword", "homoglyph/mixed-script-identifier"],
                registry.RegisteredRuleIds.Order());
            foreach (var rule in new[] { "bash.unquoted-vars", "bash.set-e-missing", "py.mutable-default-arg", "docker.add-vs-copy" })
            {
                Assert.False(registry.TryGet(rule, out var fixer));
                Assert.Null(fixer);
            }
        }

        [Fact]
        public async Task Health_is_ok()
        {
            var response = await _Factory.CreateClient().GetAsync("/health", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        [Fact]
        public async Task Environment_options_override_TOML_configuration()
        {
            var response = await _Factory.CreateClient().GetAsync("/alive", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var workspace = _Factory.Services.GetRequiredService<IOptions<WorkspaceOptions>>().Value;
            Assert.Equal(_Factory.WorkDir, workspace.WorkDir);
            var host = _Factory.Services.GetRequiredService<IOptions<HostOptions>>().Value;
            Assert.Equal(2, host.WorkerCount);
            Assert.True(_Factory.Services.GetRequiredService<IOptions<GitOptions>>().Value.TargetedFetchEnabled);
        }

        [Fact]
        public async Task Submit_validates_input()
        {
            var response = await _Factory.CreateClient().PostAsJsonAsync("/reviews",
                new {org = "", project = "p", repositoryId = "r", prId = 0});
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        [Fact]
        public async Task Submit_conflicts_when_review_already_in_flight()
        {
            var claims = _Factory.Services.GetRequiredService<InFlightClaims>();
            var holder = Guid.NewGuid();
            Assert.True(claims.TryClaim(new PrKey("o", "p", "r", 77), holder, out _));

            var response = await _Factory.CreateClient().PostAsJsonAsync("/reviews",
                new {org = "o", project = "p", repositoryId = "r", prId = 77});

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var conflict = await response.Content.ReadFromJsonAsync<ConflictResponse>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("a run for this pull request is already in flight", conflict?.Error);
            Assert.Equal(holder, conflict?.RunId);
        }

        [Fact]
        public async Task Unknown_run_is_404()
        {
            var response = await _Factory.CreateClient().GetAsync($"/reviews/{Guid.NewGuid()}", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }

        [Fact]
        public async Task Full_run_flows_submit_to_completed_with_posts()
        {
            var client = _Factory.CreateClient();
            var submit = await client.PostAsJsonAsync("/reviews",
                new {org = "o", project = "p", repositoryId = "r", prId = 42});
            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

            var body = await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            var status = await WaitForState(body!.RunId, RunState.Completed, RunState.Failed, RunState.Skipped);

            Assert.Equal(RunState.Completed, status.State);
            Assert.Contains(_Factory.Source.GeneralComments, c => c.Contains("full review"));
            Assert.Single(_Factory.Store.Runs);

            var statusResponse = await client.GetAsync(body.StatusUrl, TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
        }

        [Fact]
        public async Task Trivial_diff_run_skips_the_llm_and_publishes_a_clean_vote()
        {
            _Factory.Source.ChangedFiles = [new ChangedFile("src/A.cs", ChangedFileType.Edit)];
            _Factory.Git.Diff = """
                                diff --git a/src/A.cs b/src/A.cs
                                --- a/src/A.cs
                                +++ b/src/A.cs
                                @@ -1,2 +1,0 @@
                                -line one
                                -line two
                                """;

            var client = _Factory.CreateClient();
            var submit = await client.PostAsJsonAsync("/reviews",
                new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body = await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            var status = await WaitForState(body!.RunId, RunState.Completed, RunState.Failed, RunState.Skipped);

            Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
            Assert.Equal(RunState.Completed, status.State);
            Assert.Equal(0, _Factory.Chat.Calls); // zero LLM calls on the trivial path
            Assert.Equal(2, _Factory.Source.Votes.Count);
            Assert.All(_Factory.Source.Votes, v => Assert.Equal(ReviewerVote.NoResponse, v.Vote)); // conservative reset then final clean vote
            var run = Assert.Single(_Factory.Store.Runs);
            Assert.True(run.Success); // head is marked reviewed for the gate
        }

        [Fact]
        public async Task Different_heads_in_same_repo_complete_concurrently()
        {
            var firstPr = new PrKey("o", "p", "r", 51);
            var secondPr = new PrKey("o", "p", "r", 52);
            _Factory.Source.PullRequestsByKey[firstPr] = new PullRequest(51, "one", null, "head-one", "base", "https://clone", false, "creator-1", "PR Author");
            _Factory.Source.PullRequestsByKey[secondPr] = new PullRequest(52, "two", null, "head-two", "base", "https://clone", false, "creator-1", "PR Author");
            var cloning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var arrivals = 0;
            _Factory.Git.BeforeClone = async ct =>
            {
                if (Interlocked.Increment(ref arrivals) == 2) cloning.TrySetResult();
                await cloning.Task.WaitAsync(ct);
            };
            try
            {
                var client = _Factory.CreateClient();
                var first = await client.PostAsJsonAsync("/reviews",
                    new {org = "o", project = "p", repositoryId = "r", prId = 51});
                var second = await client.PostAsJsonAsync("/reviews",
                    new {org = "o", project = "p", repositoryId = "r", prId = 52});
                var firstBody = await first.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
                var secondBody = await second.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);

                await cloning.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                var statuses = await Task.WhenAll(
                    WaitForState(firstBody!.RunId, RunState.Completed),
                    WaitForState(secondBody!.RunId, RunState.Completed));

                Assert.All(statuses, status => Assert.Equal(RunState.Completed, status.State));
                Assert.True(_Factory.Git.MaxConcurrentClones > 1);
            }
            finally
            {
                _Factory.Source.PullRequestsByKey.Clear();
                cloning.TrySetResult();
                _Factory.Git.BeforeClone = null;
            }
        }


        [Fact]
        public async Task Draft_pr_is_skipped()
        {
            _Factory.Source.Pr = _Factory.Source.Pr with {IsDraft = true};
            try
            {
                var client = _Factory.CreateClient();
                var submit = await client.PostAsJsonAsync("/reviews",
                    new {org = "o", project = "p", repositoryId = "r", prId = 43});
                var body = await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);

                var status = await WaitForState(body!.RunId, RunState.Skipped, RunState.Failed);
                Assert.Equal(RunState.Skipped, status.State);
                Assert.Equal("PR is a draft", status.Detail);
            }
            finally
            {
                _Factory.Source.Pr = _Factory.Source.Pr with {IsDraft = false};
            }
        }

        [Fact]
        public async Task Failed_run_marks_status_and_worker_keeps_draining()
        {
            // Standalone worker with its own queue — no race with the hosted worker.
            var queue = new InMemoryReviewQueue();
            var tracker = new RunTracker();
            var standaloneWorkDir = Path.Combine(Path.GetTempPath(), "reviewforge-failing-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(standaloneWorkDir);
            var reviewOptions = new ReviewOptions();
            var failingGit = new ExplosiveGitOps(standaloneWorkDir);
            var failingBuilder = PipelineBuilderTestFactory.Create(
                _Factory.Source,
                _Factory.Store,
                failingGit,
                new FakeChatClientFactory(_Factory.Chat),
                standaloneWorkDir,
                reviewOptions);
            var worker = new ReviewWorker(queue, Options.Create(new HostOptions {WorkerCount = 1}), tracker, failingBuilder, new InFlightClaims(),
                _Factory.Store, LoggerFactory.Create(b => { }).CreateLogger<ReviewWorker>());

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var workerTask = worker.StartAsync(cts.Token);

            var pr = new PrKey("o", "p", "r", 44);
            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            Assert.True(queue.TryEnqueue(new ReviewRequest(first, pr, DateTimeOffset.UtcNow)).Accepted);
            Assert.True(queue.TryEnqueue(new ReviewRequest(second, pr, DateTimeOffset.UtcNow)).Accepted);

            for (var i = 0; i < 200 && tracker.Get(second)?.State != RunState.Failed; i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.Equal(RunState.Failed, tracker.Get(first)?.State);
            // Raw exception messages stay in the logs; the tracker exposes a generic reason.
            Assert.Equal("internal error — see run log", tracker.Get(first)!.Detail);
            Assert.Equal(RunState.Failed, tracker.Get(second)?.State); // poison message did not kill the worker

            await cts.CancelAsync();
            try
            {
                await workerTask;
            }
            catch (OperationCanceledException)
            {
            }

            try
            {
                Directory.Delete(standaloneWorkDir, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        private static string CheckoutDir(string workDir, string repositoryId, string headSha)
        {
            static string KeyComponent(string id)
            {
                var readable = string.Concat(id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12].ToLowerInvariant();
                return $"{readable}-{hash}";
            }

            return Path.Combine(workDir, "checkouts", KeyComponent(repositoryId), KeyComponent(headSha));
        }

        [Fact]
        public async Task Second_run_on_same_pr_does_not_resolve_or_repost()
        {
            _Factory.WithFindingVerification(true);
            var pr = new PrKey("o", "p", "r", 42);
            _Factory.Source.ChangedFiles = [new ChangedFile("src/A.cs", ChangedFileType.Edit)];
            _Factory.Git.Diff = "+++ b/src/A.cs\n@@ -1,1 +2,1 @@\n+bad code here\n";

            // Pre-seed the checkout so the finding's anchor verifies against a real file.
            var checkoutDir = CheckoutDir(_Factory.WorkDir, "r", "head-sha");
            Directory.CreateDirectory(Path.Combine(checkoutDir, "src"));
            File.WriteAllLines(Path.Combine(checkoutDir, "src", "A.cs"), ["line one", "bad code here", "line three"]);

            static Dictionary<string, object?> FindingArgs() => new()
            {
                ["ruleId"] = "general.other",
                ["title"] = "bad code",
                ["severity"] = "high",
                ["category"] = "bug",
                ["description"] = "bad code found",
                ["snippet"] = "bad code here",
                ["filePath"] = "src/A.cs",
                ["startLine"] = 2,
            };

            // Run 1: ingestion then genuine read-only verification.
            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", FindingArgs())),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})),
                ConfirmedFinding("general.other", "src/A.cs", "bad code here"));

            var client = _Factory.CreateClient();
            var submit1 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body1 = await submit1.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body1!.RunId, RunState.Completed);

            var run1 = Assert.Single(_Factory.Store.Runs);
            var finding1 = Assert.Single(run1.Findings);
            var key = finding1.DedupeKey;
            var threadId = finding1.ThreadId!.Value;
            Assert.Single(_Factory.Source.PostedFindings);

            // Wait for the worker to release the claim before re-submitting the same PR.
            var claims = _Factory.Services.GetRequiredService<InFlightClaims>();
            for (var i = 0; i < 200 && claims.IsHeldBy(pr, body1.RunId); i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            // Simulate the live ADO thread plus a new human comment (so run 2 clears the gate as FollowUp).
            _Factory.Source.Threads.Add(new ReviewThread(threadId, key, ReviewThreadStatus.Active,
            [
                new ThreadComment("bot", "bot", true, "finding", DateTimeOffset.UtcNow.AddMinutes(-2)),
                new ThreadComment("human", "author", false, "still failing?", DateTimeOffset.UtcNow),
            ]));
            _Factory.Store.LastRun = new PriorRun(pr, "head-sha", DateTimeOffset.UtcNow.AddMinutes(-1), [key],
                [new StoredFinding(key, "general.other", "high", "bad code", "src/A.cs", 2, threadId)]);

            // Run 2: re-record K (dedupe-rejected) and finish.
            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", FindingArgs())),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})));

            var submit2 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body2 = await submit2.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body2!.RunId, RunState.Completed);

            Assert.Single(_Factory.Source.PostedFindings); // no duplicate thread
            Assert.DoesNotContain(_Factory.Source.StatusChanges, s => s.Status == ReviewThreadStatus.Fixed);
            Assert.Contains(_Factory.Store.Runs.Last().Findings, f => f.DedupeKey == key); // carried forward
        }

        [Fact]
        public async Task Regressed_resolved_finding_reopens_thread_instead_of_reposting()
        {
            _Factory.WithFindingVerification(true);
            // F1 scenario (P1-11): run 1 posts finding K → thread auto-resolved (Fixed) →
            // run 2 re-detects K verbatim → thread 7 reopens and receives current finding
            // evidence, no duplicate thread, store row keeps thread id 7.
            var pr = new PrKey("o", "p", "r", 42);
            _Factory.Source.ChangedFiles = [new ChangedFile("src/A.cs", ChangedFileType.Edit)];
            _Factory.Git.Diff = "+++ b/src/A.cs\n@@ -1,1 +2,1 @@\n+bad code here\n";

            var checkoutDir = CheckoutDir(_Factory.WorkDir, "r", "head-sha");
            Directory.CreateDirectory(Path.Combine(checkoutDir, "src"));
            File.WriteAllLines(Path.Combine(checkoutDir, "src", "A.cs"), ["line one", "bad code here", "line three"]);

            static Dictionary<string, object?> FindingArgs() => new()
            {
                ["ruleId"] = "general.other",
                ["title"] = "bad code",
                ["severity"] = "high",
                ["category"] = "bug",
                ["description"] = "bad code found",
                ["snippet"] = "bad code here",
                ["filePath"] = "src/A.cs",
                ["startLine"] = 2,
            };

            // Run 1: ingestion then genuine read-only verification.
            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", FindingArgs())),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})),
                ConfirmedFinding("general.other", "src/A.cs", "bad code here"));

            var client = _Factory.CreateClient();
            var submit1 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body1 = await submit1.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body1!.RunId, RunState.Completed);

            var run1 = Assert.Single(_Factory.Store.Runs);
            var key = run1.Findings[0].DedupeKey;
            var threadId = run1.Findings[0].ThreadId!.Value;
            Assert.Single(_Factory.Source.PostedFindings);

            // Wait for the worker to release the claim before re-submitting the same PR.
            var claims = _Factory.Services.GetRequiredService<InFlightClaims>();
            for (var i = 0; i < 200 && claims.IsHeldBy(pr, body1.RunId); i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            // Simulate: the finding was auto-resolved (thread Fixed) and a human comment
            // keeps the gate happy for the follow-up run.
            _Factory.Source.Threads.Add(new ReviewThread(threadId, key, ReviewThreadStatus.Fixed,
            [
                new ThreadComment(_Factory.Source.User.Id, "bot", true, _Factory.Source.PostedFindingBodies[0], DateTimeOffset.UtcNow.AddMinutes(-3)),
                new ThreadComment(_Factory.Source.User.Id, "bot", true, "Resolved: this finding no longer reproduces in the latest iteration.",
                    DateTimeOffset.UtcNow.AddMinutes(-2)),
                new ThreadComment("human", "author", false, "why is this fixed?", DateTimeOffset.UtcNow),
            ]));
            _Factory.Store.LastRun = new PriorRun(pr, "head-sha", DateTimeOffset.UtcNow.AddMinutes(-1), [key],
                [new StoredFinding(key, "general.other", "high", "bad code", "src/A.cs", 2, threadId)]);

            // Run 2: re-detected regression still requires its own current verification.
            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", FindingArgs())),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})),
                ConfirmedFinding("general.other", "src/A.cs", "bad code here"));

            var submit2 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body2 = await submit2.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body2!.RunId, RunState.Completed);

            Assert.Single(_Factory.Source.PostedFindings); // no duplicate thread
            Assert.Contains(_Factory.Source.StatusChanges, s => s.ThreadId == threadId && s.Status == ReviewThreadStatus.Active);
            Assert.Contains(_Factory.Source.Replies, r => r.ThreadId == threadId && r.Text.Contains("Regressed in"));
            var row = Assert.Single(_Factory.Store.Runs.Last().Findings, f => f.DedupeKey == key);
            Assert.Equal(threadId, row.ThreadId); // reopened thread id re-stamped
        }

        [Fact]
        public async Task New_run_cannot_bypass_unknown_partial_publication()
        {
            _Factory.WithFindingVerification(true);
            var pr = new PrKey("o", "p", "r", 42);
            _Factory.Source.ChangedFiles = [new ChangedFile("src/A.cs", ChangedFileType.Edit)];
            _Factory.Git.Diff = "+++ b/src/A.cs\n@@ -1,1 +2,2 @@\n+bad code here\n+worse code here\n";

            var checkoutDir = CheckoutDir(_Factory.WorkDir, "r", "head-sha");
            Directory.CreateDirectory(Path.Combine(checkoutDir, "src"));
            File.WriteAllLines(Path.Combine(checkoutDir, "src", "A.cs"), ["line one", "bad code here", "worse code here"]);

            static Dictionary<string, object?> Finding(string snippet, int line) => new()
            {
                ["ruleId"] = "general.other",
                ["title"] = "t",
                ["severity"] = "high",
                ["category"] = "bug",
                ["description"] = "d",
                ["snippet"] = snippet,
                ["filePath"] = "src/A.cs",
                ["startLine"] = line,
            };

            // Run 1: two findings; the second post throws mid-publish (partial failure).
            _Factory.Source.ThrowOnNthPost = 2;
            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(
                    ("RecordFinding", Finding("bad code here", 2)),
                    ("RecordFinding", Finding("worse code here", 3))),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})),
                ScriptedChatClient.Text(JsonSerializer.Serialize(new[]
                {
                    new { key = ReviewForge.Core.Analysis.DedupeKey.Compute("general.other", "src/A.cs", "bad code here"), verdict = "confirmed", reason = "Current verifier evidence" },
                    new { key = ReviewForge.Core.Analysis.DedupeKey.Compute("general.other", "src/A.cs", "worse code here"), verdict = "confirmed", reason = "Current verifier evidence" },
                })));

            var client = _Factory.CreateClient();
            var submit1 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body1 = await submit1.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body1!.RunId, RunState.Failed);

            var posted = Assert.Single(_Factory.Source.PostedFindings); // exactly one landed before the fault
            var postedKey = posted.Finding.DedupeKey!;
            var postedThreadId = posted.ThreadId;

            var claims = _Factory.Services.GetRequiredService<InFlightClaims>();
            for (var i = 0; i < 200 && claims.IsHeldBy(pr, body1.RunId); i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
            }

            // The successfully-posted thread survives the failed run (ADO is the source of truth).
            _Factory.Source.Threads.Add(new ReviewThread(postedThreadId, postedKey, ReviewThreadStatus.Active,
                [new ThreadComment(_Factory.Source.User.Id, "bot", true, _Factory.Source.PostedFindingBodies[0], DateTimeOffset.UtcNow)]));

            // An unobserved second operation belongs to the original run; a new request cannot bypass it.
            var modelCalls = _Factory.Chat.Calls;
            _Factory.Source.ThrowOnNthPost = null;
            var submit2 = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body2 = await submit2.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body2!.RunId, RunState.Skipped);

            Assert.Single(_Factory.Source.PostedFindings);
            Assert.Equal(modelCalls, _Factory.Chat.Calls);
            Assert.False((await _Factory.Store.GetSourcePublicationAsync(body1.RunId, TestContext.Current.CancellationToken))!.IsComplete);
            Assert.False(await _Factory.Store.IsExecutionFinalizedAsync(body1.RunId, TestContext.Current.CancellationToken));
        }

        private static Microsoft.Extensions.AI.ChatResponse ConfirmedFinding(string rule, string path, string snippet)
            => ScriptedChatClient.Text(JsonSerializer.Serialize(new[] { new
            {
                key = ReviewForge.Core.Analysis.DedupeKey.Compute(rule, path, snippet),
                verdict = "confirmed", reason = "Read-only verifier confirmed the current claim",
            } }));

        private sealed class ExplosiveGitOps(string repoDir) : FakeGitOps
        {
            public override Task<string> CloneOrOpenAsync(string cloneUrl, string workDir, string? pat, CancellationToken ct, string? mirrorPath = null)
                => Task.FromResult(repoDir);

            public override Task<string> GetDiffAsync(string repoPath, string baseSha, string headSha, CancellationToken ct, DiffBudget? budget = null)
                => throw new InvalidOperationException("git exploded");
        }

        [Fact]
        public async Task AutoFix_disabled_by_default_posts_no_suggestions()
        {
            var pr = new PrKey("o", "p", "r", 42);
            _Factory.Source.ChangedFiles = [new ChangedFile("script.sh", ChangedFileType.Edit)];
            _Factory.Git.Diff = "+++ b/script.sh\n@@ -1,1 +2,1 @@\n+echo $name\n";

            var checkoutDir = CheckoutDir(_Factory.WorkDir, "r", "head-sha");
            Directory.CreateDirectory(checkoutDir);
            var scriptPath = Path.Combine(checkoutDir, "script.sh");
            File.WriteAllLines(scriptPath, ["#!/bin/sh", "echo $name"]);
            var originalScript = File.ReadAllBytes(scriptPath);

            _Factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "bash" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?>
                {
                    ["ruleId"] = "bash.unquoted-vars",
                    ["title"] = "unquoted variable",
                    ["severity"] = "medium",
                    ["category"] = "bug",
                    ["description"] = "quote it",
                    ["snippet"] = "echo $name",
                    ["filePath"] = "script.sh",
                    ["startLine"] = 2,
                })),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})));

            var client = _Factory.CreateClient();
            var submit = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body = await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
            await WaitForState(body!.RunId, RunState.Completed);

            Assert.Empty(_Factory.Source.PostedFindings); // disabled verification waits for explicit human approval
            Assert.Empty(_Factory.Source.PostedFindingBodies);
            var pending = Assert.Single(_Factory.Store.Runs.Single().FindingObservations!);
            Assert.Equal(FindingVerificationStatus.Unverified, pending.Verification);
            Assert.Equal("disabled", pending.VerificationReason);
            Assert.Empty(_Factory.Source.PostedSuggestions);
            Assert.DoesNotContain(_Factory.Source.GeneralComments, c => c.Contains("Auto-fixes"));
            // The checkout was untouched by the auto-fix stage.
            Assert.Equal(originalScript, File.ReadAllBytes(scriptPath));
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AutoFix_enabled_publishes_suggestion_only_for_registered_rule(bool deterministicStub)
        {
            var logs = new List<string>();
            await using var factory = new ReviewForgeFactory()
                .WithAutoFix(deterministicStub: deterministicStub).WithFindingVerification(true).WithLogCollector(logs);
            var pr = new PrKey("o", "p", "r", 42);
            factory.Source.ChangedFiles = [new ChangedFile("script.sh", ChangedFileType.Edit)];
            factory.Git.Diff = "+++ b/script.sh\n@@ -1,1 +2,1 @@\n+echo $name\n";
            factory.Source.RetainPublicationEvidence = true;
            factory.Source.Pr = factory.Source.Pr with { Id = 42 };
            factory.Git.LocalHeadSha = "head-sha";
            factory.Git.AfterCheckout = repo => File.WriteAllLines(Path.Combine(repo, "script.sh"), ["#!/bin/sh", "echo $name"]);

            var checkoutDir = CheckoutDir(factory.WorkDir, "r", "head-sha");
            Directory.CreateDirectory(checkoutDir);
            var scriptPath = Path.Combine(checkoutDir, "script.sh");
            File.WriteAllLines(scriptPath, ["#!/bin/sh", "echo $name"]);

            factory.Chat.Reset(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "bash" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?>
                {
                    ["ruleId"] = "bash.unquoted-vars",
                    ["title"] = "unquoted variable",
                    ["severity"] = "medium",
                    ["category"] = "bug",
                    ["description"] = "quote it",
                    ["snippet"] = "echo $name",
                    ["filePath"] = "script.sh",
                    ["startLine"] = 2,
                })),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> {["reviewSummary"] = "done"})),
                ConfirmedFinding("bash.unquoted-vars", "script.sh", "echo $name"));

            var client = factory.CreateClient();
            var submit = await client.PostAsJsonAsync("/reviews", new {org = "o", project = "p", repositoryId = "r", prId = 42});
            var body = await submit.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);

            var tracker = factory.Services.GetRequiredService<RunTracker>();
            RunStatus? status = null;
            for (var i = 0; i < 200; i++)
            {
                if (tracker.Get(body!.RunId) is { } s
                    && s.State is RunState.Completed or RunState.Failed or RunState.Skipped)
                {
                    status = s;
                    break;
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.NotNull(status);
            Assert.True(status.State == RunState.Completed, string.Join("\n", logs));

            var posted = Assert.Single(factory.Source.PostedFindings);
            Assert.Equal(2, posted.Finding.Anchor!.StartLine); // anchored at the fix range
            if (!deterministicStub)
            {
                Assert.Contains(logs, message => message.Contains("bash.unquoted-vars") && message.Contains("has no registered fixer"));
                Assert.Contains(logs, message => message.Contains("bash.set-e-missing") && message.Contains("has no registered fixer"));
                Assert.Null(posted.Finding.AppliedFix);
                Assert.DoesNotContain("```suggestion", factory.Source.PostedFindingBodies[0]);
                Assert.DoesNotContain("**Fix available**", factory.Source.PostedFindingBodies[0]);
                Assert.Empty(factory.Source.PostedSuggestions);
                Assert.DoesNotContain(factory.Source.GeneralComments, c => c.Contains("Auto-fixes"));
                Assert.Equal("echo $name", File.ReadAllLines(scriptPath)[1]);
                Assert.All(Assert.Single(factory.Store.Runs).Findings, f => Assert.Null(f.AppliedFixJson));
                return;
            }
            Assert.DoesNotContain("```suggestion", factory.Source.PostedFindingBodies[0]);
            Assert.Contains("```suggestion", Assert.Single(factory.Source.PostedSuggestions).Body);
            // The source review stays plain; temporary edits live only in its private continuation checkout.
            Assert.Equal("echo $name", File.ReadAllLines(scriptPath)[1]);
            var run = Assert.Single(factory.Store.Runs);
            var checkpoint = await factory.Store.GetFixContinuationAsync(run.Id, TestContext.Current.CancellationToken);
            Assert.NotNull(checkpoint);
            Assert.True(checkpoint.IsComplete);
            Assert.Equal("script.sh", Assert.Single(checkpoint.Selection.Items).Proposal!.FilePath);
            Assert.Equal(FixOrigin.Deterministic, checkpoint.Selection.Items[0].Origin);
        }
    }
}

[Collection("ReviewForge service host")]
public class QueueSaturationEndpointTests
{
    [Fact]
    public async Task Submit_returns_503_when_queue_is_full()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var queue = factory.Services.GetRequiredService<IReviewQueue>();

        for (var i = 0; i < queue.Capacity; i++)
        {
            Assert.True(queue.TryEnqueue(new ReviewRequest(
                Guid.NewGuid(),
                new PrKey("o", "p", "r", i + 1),
                DateTimeOffset.UtcNow)).Accepted);
        }

        var response = await client.PostAsJsonAsync("/reviews",
            new {org = "o", project = "p", repositoryId = "r", prId = queue.Capacity + 1});

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}

[Collection("ReviewForge service host")]
public class DiWiringTests
{
    private static IConfiguration BuildConfig(Dictionary<string, string?>? extra = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Ado:OrgUrl"] = "https://dev.azure.com/test",
            ["Ado:Project"] = "test",
            ["Reasoning:Provider"] = "openai",
            ["Reasoning:Model"] = "m",
            ["Workspace:WorkDir"] = Path.Combine(Path.GetTempPath(), "rf-di-" + Guid.NewGuid().ToString("N")),
            ["Persistence:StoreConnectionString"] = $"Data Source={Path.Combine(Path.GetTempPath(), "rf-di-" + Guid.NewGuid().ToString("N") + ".db")}",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                values[key] = value;
            }
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }

    private static void WithPat(Action action)
    {
        var previousPat = Environment.GetEnvironmentVariable("REVIEWFORGE_ADO_PAT");
        Environment.SetEnvironmentVariable("REVIEWFORGE_ADO_PAT", "test-pat");
        try
        {
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable("REVIEWFORGE_ADO_PAT", previousPat);
        }
    }

    [Fact]
    public void AddReviewForge_registers_and_validates()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig());
            using var provider = services.BuildServiceProvider();

            Assert.NotNull(provider.GetRequiredService<IReviewQueue>());
            Assert.NotNull(provider.GetRequiredService<RunTracker>());
            Assert.NotNull(provider.GetRequiredService<InFlightClaims>());
            Assert.NotNull(provider.GetRequiredService<TimeProvider>());
            Assert.NotNull(provider.GetRequiredService<IGitOps>());
            Assert.NotNull(provider.GetRequiredService<IChatClientFactory>());
            Assert.NotNull(provider.GetRequiredService<IFindingStore>());
            Assert.NotNull(provider.GetRequiredService<IPullRequestSource>());
            var request = new ReviewRequest(Guid.NewGuid(), new PrKey("o", "p", "r", 1), DateTimeOffset.UtcNow);
            using var context = new ReviewContext(request.Pr, request.EnqueuedAt, request.RunId);
            Assert.NotNull(provider.GetRequiredService<IPipelineBuilder>().Build(RunKind.Review, request, context));
        });
    }

    [Fact]
    public void Default_queue_is_SQLite_and_preserves_accepted_requests_across_providers()
    {
        WithPat(() =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "rf-default-queue-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                var configuration = BuildConfig(new Dictionary<string, string?>
                {
                    ["Persistence:StoreConnectionString"] = $"Data Source={Path.Combine(directory, "queue.db")};Pooling=False",
                });
                var request = new ReviewRequest(Guid.NewGuid(), new PrKey("o", "p", "r", 1), DateTimeOffset.UtcNow);
                for (var restart = 0; restart < 2; restart++)
                {
                    var services = new ServiceCollection();
                    services.AddLogging();
                    services.AddReviewForge(configuration);
                    using var provider = services.BuildServiceProvider();
                    provider.GetRequiredService<IPersistenceInitializer>()
                        .InitializeAsync(TestContext.Current.CancellationToken).GetAwaiter().GetResult();
                    var queue = Assert.IsType<ReviewForge.Infrastructure.Persistence.SqliteReviewQueue>(
                        provider.GetRequiredService<IReviewQueue>());
                    if (restart == 0)
                        Assert.True(queue.TryEnqueue(request).Accepted);
                    else
                        Assert.Equal(request.RunId, queue.TryGetQueued(request.RunId)!.RunId);
                }
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        });
    }

    [Fact]
    public void WorkspaceStartupTask_is_registered_before_pipeline_workers()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig());

            // Hosted services start in registration order; the startup task must create the
            // work/findings directories before any worker can dequeue and build a pipeline.
            var hosted = services
                .Where(d => d.ServiceType == typeof(IHostedService))
                .Select(d => d.ImplementationType)
                .ToArray();
            var startup = Array.IndexOf(hosted, typeof(WorkspaceStartupTask));

            Assert.True(startup >= 0, "WorkspaceStartupTask is not registered");
            Assert.True(Array.IndexOf(hosted, typeof(ReviewWorker)) > startup);
            Assert.True(Array.IndexOf(hosted, typeof(DiscoverySweepWorker)) > startup);
            Assert.True(Array.IndexOf(hosted, typeof(CheckoutEvictionWorker)) > startup);
        });
    }

    [Fact]
    public void ChatClientFactory_is_singleton_and_disposed_with_provider()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig());
            using var provider = services.BuildServiceProvider();
            var a = provider.GetRequiredService<IChatClientFactory>();
            var b = provider.GetRequiredService<IChatClientFactory>();
            Assert.Same(a, b);
        });
    }


    [Fact]
    public void ReasoningEffort_binds_from_config()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig(new Dictionary<string, string?>
            {
                ["Review:ReasoningEffort"] = "High",
            }));
            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;
            Assert.Equal(ReasoningEffort.High, options.ReasoningEffort);
        });
    }

    [Fact]
    public void ReasoningEffort_defaults_to_null_when_absent()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig());
            using var provider = services.BuildServiceProvider();

            var options = provider.GetRequiredService<IOptions<ReviewOptions>>().Value;
            Assert.Null(options.ReasoningEffort);
        });
    }

    [Fact]
    public void Missing_sections_fail_fast_on_first_resolution()
    {
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddReviewForge(config);
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<AdoOptions>>().Value);
        Assert.Contains("OrgUrl", ex.Message);
    }

    [Fact]
    public void Invalid_clean_run_vote_fails_fast()
    {
        var reviewOptions = new ReviewOptions {CleanRunVote = "Bogus"};
        Assert.Throws<InvalidOperationException>(() =>
            Pipelines.Review(reviewOptions, new AutoFixOptions(), new VerifyFindingsOptions(), hasGitOps: true));
    }

    [Fact]
    public void Startup_throws_when_sweep_enabled_without_creators()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            var ex = Assert.Throws<InvalidOperationException>(() =>
                services.AddReviewForge(BuildConfig(new Dictionary<string, string?> {["Discovery:SweepInterval"] = "00:30:00"})));
            Assert.Contains("Discovery:Creators", ex.Message);
        });
    }

    [Fact]
    public void Startup_allows_explicit_allow_all_creators()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig(new Dictionary<string, string?>
            {
                ["Discovery:SweepInterval"] = "00:30:00",
                ["Discovery:AllowAllCreators"] = "true",
            }));
            using var provider = services.BuildServiceProvider();
            Assert.NotNull(provider.GetRequiredService<DiscoveryService>());
        });
    }

    [Fact]
    public void Startup_allows_empty_creators_when_sweep_disabled()
    {
        WithPat(() =>
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddReviewForge(BuildConfig());
            using var provider = services.BuildServiceProvider();
            Assert.NotNull(provider.GetRequiredService<DiscoveryService>());
        });
    }
}

[Collection("ReviewForge service host")]
public class ApiDocsDisabledTests : IAsyncLifetime
{
    private readonly ReviewForgeFactory _Factory = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _Factory.Dispose();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Docs_urls_are_404_when_disabled()
    {
        var client = _Factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/scalar/v1", TestContext.Current.CancellationToken)).StatusCode);
    }
}

[Collection("ReviewForge service host")]
public class ApiDocsEnabledTests : IAsyncLifetime
{
    private readonly ReviewForgeFactory _Factory = new();

    // The env var is read by Program.cs when the host boots (lazy, on CreateClient) — set it in
    // the constructor and clear it on dispose, since env vars are process-wide.
    public ApiDocsEnabledTests()
    {
        Environment.SetEnvironmentVariable("ApiDocs__Enabled", "true");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _Factory.Dispose();
        Environment.SetEnvironmentVariable("ApiDocs__Enabled", null);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Openapi_document_is_served_with_metadata()
    {
        var client = _Factory.CreateClient();
        var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("/reviews", json);
        Assert.Contains("SubmitReviewRequest", json);
        Assert.Contains("reviewforge API", json);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var apiKeyScheme = root.GetProperty("components")
            .GetProperty("securitySchemes")
            .GetProperty("ApiKey");
        Assert.Equal("apiKey", apiKeyScheme.GetProperty("type").GetString());
        Assert.Equal("header", apiKeyScheme.GetProperty("in").GetString());
        Assert.Equal("X-Api-Key", apiKeyScheme.GetProperty("name").GetString());
        Assert.True(root.GetProperty("paths")
            .GetProperty("/reviews")
            .GetProperty("post")
            .GetProperty("security")[0]
            .TryGetProperty("ApiKey", out _));
    }

    [Fact]
    public async Task Scalar_ui_is_served()
    {
        var client = _Factory.CreateClient();
        var response = await client.GetAsync("/scalar/v1", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public void Rejects_zero_worker_count_via_options_validation()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Ado:OrgUrl"] = "https://dev.azure.com/test",
                ["Ado:Project"] = "test",
                ["Reasoning:Provider"] = "openai",
                ["Reasoning:Model"] = "test-model",
                ["Host:WorkerCount"] = "0",
            })
            .Build();
        services.AddReviewForge(configuration);
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<HostOptions>>().Value);

        Assert.Contains("WorkerCount must be between 1 and 64", ex.Message);
    }
}

[Collection("ReviewForge service host")]
public class OtlpEnabledTests : IAsyncLifetime
{
    private readonly ReviewForgeFactory _Factory = new();

    // Read by AddReviewForge when the OTel SDK is realized (lazy, on host start) — set it in
    // the constructor and clear it on dispose, since env vars are process-wide.
    public OtlpEnabledTests()
    {
        Environment.SetEnvironmentVariable("Host__OtlpEnabled", "true");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _Factory.Dispose();
        Environment.SetEnvironmentVariable("Host__OtlpEnabled", null);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Host_boots_with_otlp_exporter_enabled()
    {
        var client = _Factory.CreateClient();
        var response = await client.GetAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}

[Collection("ReviewForge service host")]
public sealed class QueueFailureTests
{
    [Fact]
    public async Task Queue_failure_releases_claim()
    {
        using var factory = new ReviewForgeFactory();
        factory.Services.GetRequiredService<InMemoryReviewQueue>().Complete();
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/reviews",
            new {org = "o", project = "p", repositoryId = "closed", prId = 99});

        Assert.NotEqual(HttpStatusCode.Accepted, response.StatusCode);
        var claims = factory.Services.GetRequiredService<InFlightClaims>();
        Assert.True(claims.TryClaim(new PrKey("o", "p", "closed", 99), Guid.NewGuid(), out _));
    }

    [Fact]
    public async Task SubmitReview_fast_worker_never_reports_queued_after_completion()
    {
        using var factory = new ReviewForgeFactory();
        var tracker = factory.Services.GetRequiredService<RunTracker>();
        var client = factory.CreateClient();

        var response = await client.PostAsJsonAsync("/reviews",
            new {org = "o", project = "p", repositoryId = "r", prId = 1});
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(body);

        // Wait for the run to reach a terminal state, then keep polling briefly: the
        // sticky-terminal invariant guarantees it can never flip back to Queued.
        for (var i = 0; i < 400 && tracker.Get(body.RunId)?.State is not (RunState.Completed or RunState.Failed or RunState.Skipped); i++)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.True(tracker.Get(body.RunId)?.State is RunState.Completed or RunState.Failed,
            $"expected a terminal state, got {tracker.Get(body.RunId)?.State}");
        for (var i = 0; i < 20; i++)
        {
            Assert.NotEqual(RunState.Queued, tracker.Get(body.RunId)?.State);
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }
}

[Collection("ReviewForge service host")]
public sealed class ApiDocsTests
{
    [Fact]
    public void WarnIfExposed_enabled_without_auth_logs_warning()
    {
        var sink = new List<string>();
        var provider = new CollectingLoggerProvider(sink);

        ApiDocsRegistration.WarnIfExposed(
            new ApiDocsOptions {Enabled = true},
            authConfigured: false,
            provider.CreateLogger("test"));

        Assert.Contains(sink, m => m.Contains("no authentication"));
    }

    [Fact]
    public void WarnIfExposed_enabled_with_auth_stays_silent()
    {
        var sink = new List<string>();
        var provider = new CollectingLoggerProvider(sink);

        ApiDocsRegistration.WarnIfExposed(
            new ApiDocsOptions {Enabled = true},
            authConfigured: true,
            provider.CreateLogger("test"));

        Assert.Empty(sink);
    }

    [Fact]
    public void WarnIfExposed_disabled_stays_silent()
    {
        var sink = new List<string>();
        var provider = new CollectingLoggerProvider(sink);

        ApiDocsRegistration.WarnIfExposed(
            new ApiDocsOptions {Enabled = false},
            authConfigured: false,
            provider.CreateLogger("test"));

        Assert.Empty(sink);
    }

    [Fact]
    public async Task DocsEndpoints_are_not_mapped_by_default()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Enabled_without_api_keys_warns_at_startup()
    {
        var previous = Environment.GetEnvironmentVariable("ApiDocs__Enabled");
        try
        {
            Environment.SetEnvironmentVariable("ApiDocs__Enabled", "true");
            var sink = new List<string>();
            // No keys + the development opt-out: the host boots (fail-closed otherwise)
            // and the docs warning must fire for the effectively unauthenticated API.
            using var factory = new ReviewForgeFactory()
                .WithoutWorkers()
                .WithDevelopmentOptOut()
                .WithLogCollector(sink);
            _ = factory.CreateClient();

            Assert.Contains(sink, m => m.Contains("no authentication"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ApiDocs__Enabled", previous);
        }
    }

    [Fact]
    public async Task DocsEndpoints_are_mapped_when_enabled()
    {
        var previous = Environment.GetEnvironmentVariable("ApiDocs__Enabled");
        try
        {
            Environment.SetEnvironmentVariable("ApiDocs__Enabled", "true");
            using var factory = new ReviewForgeFactory().WithoutWorkers();
            var client = factory.CreateClient();

            var response = await client.GetAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("application/json", response.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ApiDocs__Enabled", previous);
        }
    }
}
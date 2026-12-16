using Bunit;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Service.Components.Dashboard;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;
using TestContext = Xunit.TestContext;

namespace ReviewForge.Service.Tests;

public sealed class FindingObservationWorkerTests
{
    [Fact]
    public async Task Draft_without_verification_completes_with_unverified_not_run_evidence_and_no_automatic_writes()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-unverified-draft-" + Guid.NewGuid().ToString("N"));
        var key = new PrKey("org", "project", "repo", 1);
        var source = new FakePullRequestSource { ChangedFiles = [new("A.cs", ChangedFileType.Edit)] };
        var store = new FakeFindingStore();
        var git = new FakeGitOps
        {
            Diff = "diff --git a/A.cs b/A.cs\n--- a/A.cs\n+++ b/A.cs\n@@ -1 +1 @@\n-old\n+var value = ReadValue();\n",
        };
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "csharp" })),
            ScriptedChatClient.FunctionCalls(
                ("RecordFinding", new Dictionary<string, object?>
                {
                    ["ruleId"] = "csharp.null-deref", ["title"] = "Value may be null", ["severity"] = "high",
                    ["category"] = "bug", ["description"] = "full claim", ["snippet"] = "var value = ReadValue();",
                    ["filePath"] = "A.cs", ["startLine"] = 1,
                }),
                ("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "done" })))
        {
            ThrowOnResponseAfterCalls = 2,
            ThrowOnResponse = new InvalidOperationException("Verification must not be invoked."),
        };
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "findings"));
            var pool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), root);
            using (var checkout = await pool.AcquireAsync(key.RepositoryId, source.Pr.CloneUrl,
                       source.Pr.TargetCommitSha, source.Pr.SourceCommitSha, ct))
                File.WriteAllText(Path.Combine(checkout.Path, "A.cs"), "var value = ReadValue();\n");
            var chats = new FakeChatClientFactory(chat);
            var builder = PipelineBuilderTestFactory.Create(source, store, git, chats, root);
            var request = new ReviewRequest(Guid.NewGuid(), key, DateTimeOffset.UtcNow, Kind: RunKind.ReviewDraft);
            using var context = new ReviewContext(key, request.EnqueuedAt, request.RunId) { RunKind = request.Kind };

            await builder.Build(request.Kind, request, context).RunAsync(context, ct);

            var run = Assert.Single(store.Runs);
            Assert.True(run.Success);
            Assert.Equal(nameof(RunKind.ReviewDraft), run.Pipeline);
            Assert.DoesNotContain(nameof(StageId.VerifyFindings), context.PlannedStages);
            var observation = Assert.Single(run.FindingObservations!);
            Assert.Equal(FindingValidationStatus.Accepted, observation.Validation);
            Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
            Assert.Equal("not-run", observation.VerificationReason);
            Assert.Equal("none", observation.VerificationProvenance);
            Assert.Null(observation.VerificationExplanation);
            Assert.Equal(FindingLikelihood.Unknown, observation.Likelihood);
            Assert.Single(run.Findings);
            Assert.Equal(2, chat.Calls);
            Assert.Empty(source.PostedFindings);
            Assert.Empty(source.GeneralComments);
            Assert.Empty(source.StatusChanges);
            Assert.Empty(source.Votes);
            Assert.Empty(source.Replies);
            Assert.Empty(git.Commits);
            Assert.Empty(git.PushAttempts);

            var runs = new RunSubmissionService(new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(), store,
                TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
            var details = await new RunDetailsService(runs, store, store).GetAsync(run.Id, ct);
            var finding = Assert.Single(details!.Findings);
            Assert.True(finding.CanDecide);
            Assert.Equal(FindingVerificationStatus.Unverified, finding.Evidence!.Verification);
            Assert.Equal("not-run", finding.Evidence.VerificationReason);
            var drafts = new DraftReviewService(store, source, new InFlightClaims(), runs, store,
                Options.Create(new ReviewOptions()), chats);
            var publication = await drafts.PublishAsync(run.Id, null, ct);
            Assert.True(publication.Accepted);
            Assert.Equal(0, publication.PublishedCount);
            Assert.Empty(source.PostedFindings);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Strict_verifier_failure_is_persisted_with_full_candidate_but_no_dedupe_identity()
    {
        var key = new PrKey("org", "project", "repo", 1);
        var queue = new InMemoryReviewQueue();
        var tracker = new RunTracker();
        var claims = new InFlightClaims();
        var store = new FakeFindingStore();
        var request = new ReviewRequest(Guid.NewGuid(), key, DateTimeOffset.UtcNow, Kind: RunKind.ReviewDraft);
        Assert.True(queue.TryEnqueue(request).Accepted);
        using var pipeline = new StrictFailurePipeline(abstains: false);
        using var worker = new ReviewWorker(queue, Options.Create(new HostOptions { WorkerCount = 1 }),
            tracker, pipeline, claims, store, NullLogger<ReviewWorker>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await worker.StartAsync(timeout.Token);
        try
        {
            ReviewRun? run = null;
            for (var i = 0; i < 200 && run is null; i++)
            {
                await Task.Delay(25, TestContext.Current.CancellationToken);
                run = await store.GetRunAsync(request.RunId, TestContext.Current.CancellationToken);
            }
            Assert.NotNull(run);
            await worker.StopAsync(CancellationToken.None);
            Assert.False(run.Success);
            Assert.Equal("ReviewDraft", run.Pipeline);
            Assert.Empty(run.Findings);
            var observation = Assert.Single(run.FindingObservations!);
            Assert.Equal(FindingValidationStatus.Accepted, observation.Validation);
            Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
            Assert.Equal("malformed-response", observation.VerificationReason);
            Assert.Contains("full claim", observation.FindingJson);
            Assert.Empty(await store.GetKnownDedupeKeysAsync(key, TestContext.Current.CancellationToken));

            var runs = new RunSubmissionService(queue, tracker, claims, store, TimeProvider.System,
                NullLogger<RunSubmissionService>.Instance);
            var details = await new RunDetailsService(runs, store, store).GetAsync(request.RunId, timeout.Token);
            var projected = Assert.Single(details!.Findings);
            Assert.Equal(observation.Verification, projected.Evidence!.Verification);
            Assert.Equal(observation.VerificationReason, projected.Evidence.VerificationReason);
            Assert.False(projected.CanDecide);
            Assert.False(projected.PublicationEligible);
            var decision = await new FindingDecisionService(store, store, TimeProvider.System, claims)
                .DecideAsync(run.Id, projected.FindingId, run.HeadSha, FindingDecisionState.Approved, null,
                    "dashboard-session", 0, timeout.Token);
            Assert.Equal(FindingDecisionStatus.RunNotEditable, decision.Status);
            var source = new FakePullRequestSource();
            var drafts = new DraftReviewService(store, source, claims, runs, store, Options.Create(new ReviewOptions()), new FakeChatClientFactory(new ScriptedChatClient()));
            var published = await drafts.PublishSelectedAsync(run.Id,
                new(run.HeadSha, [new(projected.FindingId, 1)]), timeout.Token);
            Assert.False(published.Accepted);
            Assert.Equal("run-not-publishable", published.ErrorCode);
            Assert.False((await drafts.PublishAsync(run.Id, null, timeout.Token)).Accepted);
            Assert.Empty(source.PostedFindings);
            await using var rendering = new BunitContext();
            var card = rendering.Render<RunFindingCard>(p => p.Add(c => c.Finding, projected).Add(c => c.HeadSha, run.HeadSha));
            Assert.Contains(observation.Verification.ToString(), card.Markup);
            Assert.Contains(observation.VerificationReason, card.Markup);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Abstention_completes_with_durable_evidence_and_remains_eligible_for_human_approval(RunKind kind)
    {
        var ct = TestContext.Current.CancellationToken;
        using var pipeline = new StrictFailurePipeline(abstains: true);
        var key = new PrKey("org", "project", "repo", 1);
        using var context = new ReviewContext(key, DateTimeOffset.UtcNow) { RunKind = kind };
        await pipeline.ExecuteAsync(context, ct);
        var store = new FakeFindingStore();
        if (kind == RunKind.ReviewDraft) await new PersistDraftRunStage(store).ExecuteAsync(context, ct);
        else await new PersistRunStage(store).ExecuteAsync(context, ct);
        var run = Assert.Single(store.Runs);
        Assert.True(run.Success);
        Assert.Equal(kind.ToString(), run.Pipeline);
        var observation = Assert.Single(run.FindingObservations!);
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("insufficient-context", observation.VerificationReason);
        Assert.Equal("Caller code is unavailable.", observation.VerificationExplanation);
        Assert.Equal(observation.FindingJson, Assert.Single(run.Findings).FindingJson);
        Assert.Equal(1, FindingObservationCounts.From(run.FindingObservations!).Accepted);
        var runs = new RunSubmissionService(new InMemoryReviewQueue(), new RunTracker(), new InFlightClaims(), store,
            TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
        var details = await new RunDetailsService(runs, store, store).GetAsync(run.Id, ct);
        var finding = Assert.Single(details!.Findings);
        Assert.Equal("full claim", finding.Candidate!.Description);
        Assert.Equal(finding.Candidate, finding.AcceptedFinding);
        Assert.Equal(FindingVerificationStatus.Unverified, finding.Evidence!.Verification);
        Assert.Equal("insufficient-context", finding.Evidence.VerificationReason);
        Assert.Equal("Caller code is unavailable.", finding.Evidence.VerificationExplanation);
        Assert.True(finding.PublicationEligible);
        Assert.Equal(kind == RunKind.ReviewDraft, finding.CanDecide);
        if (kind == RunKind.ReviewDraft)
        {
            var decision = await new FindingDecisionService(store, store, TimeProvider.System, new InFlightClaims())
                .DecideAsync(run.Id, finding.FindingId, run.HeadSha, FindingDecisionState.Approved, null, "header-key", 0, ct);
            Assert.Equal(FindingDecisionStatus.Saved, decision.Status);
            Assert.True(Assert.Single(FindingDecisionService.ResolveFindings(run)).PublicationEligible);
        }
        await using var rendering = new BunitContext();
        var card = rendering.Render<RunFindingCard>(p => p.Add(c => c.Finding, finding).Add(c => c.HeadSha, run.HeadSha));
        Assert.Contains("Unverified", card.Markup);
        Assert.Contains("insufficient-context", card.Markup);
        Assert.Contains("Caller code is unavailable.", card.Markup);
    }

    // Single-use boundary double: the worker owns failure finalization, while the real
    // verifier records its failure before throwing. No production pipeline needs IO here.
    private sealed class StrictFailurePipeline(bool abstains) : IPipelineBuilder, IReviewStage, IDisposable
    {
        private readonly string _Repo = CreateRepo();
        private static string CreateRepo()
        {
            var path = Path.Combine(Path.GetTempPath(), "reviewforge-worker-verifier-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "code.cs"), "var value = ReadValue();");
            return path;
        }
        public void Dispose() => Directory.Delete(_Repo, recursive: true);
        public string Name => "verify-findings";
        public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
            => new([this], NullLogger<ReviewPipeline>.Instance);

        public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
        {
            var finding = new RichFinding
            {
                DedupeKey = "candidate", RuleId = "security/test", Severity = "high", Category = "security",
                Title = "candidate", Description = "full claim", Anchor = new("code.cs", 1, 1),
            };
            ctx.Fetch = ctx.Fetch with { PullRequest = new FakePullRequestSource().Pr };
            ctx.Repository = ctx.Repository with { RepoDir = _Repo };
            ctx.Reasoning.Collector.AddFinding(finding);
            ctx.Validation = ctx.Validation with { AcceptedFindings = [finding] };
            ctx.ObserveValidation(finding, FindingValidationStatus.Accepted, "anchor-in-diff");
            var chat = abstains
                ? new ScriptedChatClient(ScriptedChatClient.Text("""[{"key":"candidate","verdict":"insufficient-context","reason":"Caller code is unavailable."}]"""))
                : new ScriptedChatClient(ScriptedChatClient.Text("malformed"), ScriptedChatClient.Text("malformed"));
            var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true });
            await stage.ExecuteAsync(ctx, ct);
        }
    }
}

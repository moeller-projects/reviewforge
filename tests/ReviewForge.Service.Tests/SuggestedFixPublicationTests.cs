using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class SuggestedFixPublicationTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly PrKey Key = new("org", "project", "repo", 1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configured_review_publication_controls_inline_and_general_prose_without_changing_saved_findings(bool include)
    {
        var review = ReviewConfiguration(include);
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var chat = new FakeChatClientFactory(new ScriptedChatClient());
        var autoFix = new AutoFixOptions();
        var workDir = Path.GetTempPath();
        var catalog = new StageCatalog(source, store,
            new RepoCheckoutPool(new FakeGitOps(), new FakeWorkspaceFs(), workDir), null,
            TimeProvider.System, NullLoggerFactory.Instance, Options.Create(review), Options.Create(new ResolveOptions()),
            Options.Create(new WorkspaceOptions { WorkDir = workDir }), Options.Create(autoFix),
            Options.Create(new VerifyFindingsOptions()), [], null, new PipelineBuilderTestFactory.UnusedProcessRunner(),
            new PushCredentials("fixture-pat", "ReviewForge", "bot@example.test"),
            chat);
        var request = new ReviewRequest(Guid.NewGuid(), Key, DateTimeOffset.UtcNow);
        var definition = Pipelines.Review(review, autoFix, new VerifyFindingsOptions(), hasGitOps: false);
        var stage = catalog.Create(StageId.PublishFindings,
            new PipelineBuildContext(definition, request, new AgentFactory(chat, Options.Create(review), NullLoggerFactory.Instance).Create()));
        var findings = Findings();
        using var ctx = new ReviewContext(Key, request.EnqueuedAt, request.RunId)
        {
            Fetch = new() { PullRequest = source.Pr, CurrentUser = source.User },
            Validation = new() { AcceptedFindings = findings },
            Reasoning = new() { Result = new() { Findings = findings, Narrative = new(), Uncertainties = [] } },
        };

        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        AssertPublishedBodies(source, include);
        Assert.All(ctx.Validation.AcceptedFindings, f => Assert.Equal("proposed correction", f.Suggestion));
        AssertStoredSuggestions(Assert.Single(store.Runs));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Configured_draft_publication_controls_both_comment_routes_and_keeps_query_payloads(bool include, bool selected)
    {
        var source = new FakePullRequestSource();
        var store = new FakeFindingStore();
        var claims = new InFlightClaims();
        var runs = new RunSubmissionService(new InMemoryReviewQueue(), new RunTracker(), claims, store,
            TimeProvider.System, NullLogger<RunSubmissionService>.Instance);
        using var provider = new ServiceCollection()
            .AddSingleton<IFindingStore>(store).AddSingleton<IFindingDecisionStore>(store)
            .AddSingleton<IChatClientFactory>(new FakeChatClientFactory(new ScriptedChatClient()))
            .AddSingleton<IPullRequestSource>(source).AddSingleton(claims).AddSingleton(runs)
            .AddSingleton<IOptions<ReviewOptions>>(Options.Create(ReviewConfiguration(include)))
            .AddSingleton<DraftReviewService>().BuildServiceProvider();
        var service = provider.GetRequiredService<DraftReviewService>();
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), Key, source.Pr.SourceCommitSha, ReviewKind.Full,
            now.AddMinutes(-1), now, true,
            Findings().Select(f => new StoredFinding(f.DedupeKey!, f.RuleId, f.Severity, f.Title,
                f.Anchor!.FilePath, f.Anchor.StartLine, null, FindingJson: JsonSerializer.Serialize(f, JsonOptions))).ToArray(),
            Pipeline: nameof(RunKind.ReviewDraft), FindingObservations: Findings().Select(f => FindingEvidence.Model(f)).ToArray());
        store.Runs.Add(run);
        foreach (var observation in run.FindingObservations!)
            Assert.True(await store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, observation.Id.ToString("N"),
                run.HeadSha, FindingDecisionState.Approved, null, "header-key", now, 1), 0, TestContext.Current.CancellationToken));
        if (selected)
        {
            var result = await service.PublishSelectedAsync(run.Id, new(run.HeadSha,
                run.FindingObservations.Select(o => new PublishFindingSelection(o.Id.ToString("N"), 1)).ToArray()), TestContext.Current.CancellationToken);
            Assert.True(result.Accepted, result.ErrorCode);
        }
        else
        {
            var result = await service.PublishAsync(run.Id, null, TestContext.Current.CancellationToken);
            Assert.True(result.Accepted, result.Error);
        }

        AssertPublishedBodies(source, include);
        AssertStoredSuggestions(Assert.Single(store.Runs));
        var queried = await service.GetFindingsAsync(run.Id, TestContext.Current.CancellationToken);
        Assert.True(queried.Success);
        Assert.All(queried.Findings, f => Assert.Equal("proposed correction", f.Suggestion));
    }

    private static ReviewOptions ReviewConfiguration(bool include) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Review:IncludeSuggestedFix"] = include.ToString(), ["Review:CleanRunVote"] = "NoResponse",
        }).Build().GetSection("Review").Get<ReviewOptions>()!;

    private static RichFinding[] Findings() => [Finding("inline"), Finding("general") with { AnchorDowngraded = true }];

    private static RichFinding Finding(string key) => new()
    {
        RuleId = "general.logic.new-code-defect", Title = key, Severity = "medium", Category = "bug",
        Description = "verified defect", Suggestion = "proposed correction", DedupeKey = key,
        Anchor = new("src/A.cs", 1, 1),
    };

    private static void AssertPublishedBodies(FakePullRequestSource source, bool include)
    {
        var inline = Assert.Single(source.PostedFindingBodies);
        var generalIndex = source.GeneralCommentDedupeKeys.IndexOf("general");
        Assert.True(generalIndex >= 0);
        foreach (var body in new[] { inline, source.GeneralComments[generalIndex] })
        {
            Assert.Contains("verified defect", body);
            Assert.Equal(include, body.Contains("**Suggested fix**", StringComparison.Ordinal));
            Assert.Equal(include, body.Contains("proposed correction", StringComparison.Ordinal));
        }
    }

    private static void AssertStoredSuggestions(ReviewRun run) => Assert.All(run.Findings,
        row => Assert.Equal("proposed correction", JsonSerializer.Deserialize<RichFinding>(row.FindingJson!, JsonOptions)!.Suggestion));
}

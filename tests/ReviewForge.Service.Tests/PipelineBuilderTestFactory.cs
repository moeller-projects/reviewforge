using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;

namespace ReviewForge.Service.Tests;

internal static class PipelineBuilderTestFactory
{
    public static IPipelineBuilder Create(
        FakePullRequestSource source,
        IFindingStore store,
        IGitOps git,
        IChatClientFactory chatClientFactory,
        string workDir,
        ReviewOptions? review = null,
        ResolveOptions? resolve = null,
        AutoFixOptions? autoFix = null,
        IEnumerable<IFindingFixer>? findingFixers = null,
        VerifyFindingsOptions? verification = null,
        bool legacySource = false)
    {
        var reviewOptions = Options.Create(review ?? new ReviewOptions());
        var resolveOptions = Options.Create(resolve ?? new ResolveOptions());
        var autoFixOptions = autoFix ?? new AutoFixOptions
        {
            CommitAuthorName = "ReviewForge",
            CommitAuthorEmail = "bot@example.test",
        };
        var verifyOptions = Options.Create(verification ?? new VerifyFindingsOptions());
        var workspaceOptions = Options.Create(new WorkspaceOptions {WorkDir = workDir});
        var checkoutPool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), workDir);
        var loggerFactory = NullLoggerFactory.Instance;
        var credentials = new PushCredentials("test-pat", autoFixOptions.CommitAuthorName, autoFixOptions.CommitAuthorEmail);
        var fixers = (findingFixers ?? []).ToArray();
        var catalog = new StageCatalog(
            source,
            store,
            checkoutPool,
            enricher: null,
            TimeProvider.System,
            loggerFactory,
            reviewOptions,
            resolveOptions,
            workspaceOptions,
            Options.Create(autoFixOptions),
            verifyOptions,
            fixers,
            git,
            new UnusedProcessRunner(),
            credentials,
            chatClientFactory);
        var agentFactory = new AgentFactory(chatClientFactory, reviewOptions, loggerFactory);
        var builder = new ReviewPipelineBuilder(
            reviewOptions,
            resolveOptions,
            verifyOptions,
            autoFixOptions,
            git,
            agentFactory,
            catalog,
            new ResolveContextInitializer(),
            loggerFactory,
            store);
        return legacySource
            ? new LegacySourceFixtureBuilder(builder, catalog, agentFactory,
                Pipelines.Review(reviewOptions.Value, autoFixOptions, verifyOptions.Value, hasGitOps: true).Features,
                new SelectReviewFixesStage(new FindingFixerRegistry(fixers), autoFixOptions, store,
                    reviewOptions.Value.IncludeSuggestedFix, git, credentials.Pat, prepareOnly: false),
                new PersistRunStage(store, TimeProvider.System, NullLogger<PersistRunStage>.Instance, sourceRequest: null), store)
            : builder;
    }

    // Historical fixtures write the old journal with real stages; recovery always uses the production reader.
    private sealed class LegacySourceFixtureBuilder(
        IPipelineBuilder current,
        StageCatalog catalog,
        AgentFactory agents,
        PipelineFeatures features,
        SelectReviewFixesStage select,
        PersistRunStage persist,
        IFindingStore store) : IPipelineBuilder
    {
        public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
        {
            if (kind != RunKind.Review || context.ResumeFixContinuation || context.ResumeSourcePublication)
                return current.Build(kind, request, context, progress);

            context.FixThreadId = request.FixThreadId;
            var ids = new List<StageId>
            {
                StageId.FetchPrContext, StageId.ReviewGate, StageId.BeginRun, StageId.PrepareRepository,
                StageId.ClassifyRun, StageId.EnrichContext, StageId.ExecuteReasoning, StageId.ValidateFindings,
            };
            if (features.IncludeVerifyFindings) ids.Add(StageId.VerifyFindings);
            ids.AddRange([StageId.CompareFindings, StageId.SelectReviewFixes, StageId.PersistRun,
                StageId.TriageThreads, StageId.PublishFindings, StageId.BindReviewFixTargets,
                StageId.CompleteReviewSource, StageId.ContinueReviewFixes]);
            var definition = new PipelineDefinition(kind, ids, features);
            progress?.DefinitionLoaded(ids);
            context.PlannedStages = ids.Select(id => id.ToString()).ToArray();
            var build = new PipelineBuildContext(definition, request, agents.Create());
            var stages = ids.Select(id => new ProgressStage(id, id switch
            {
                StageId.SelectReviewFixes => select,
                StageId.PersistRun => persist,
                _ => catalog.Create(id, build),
            }, progress, store));
            return new ReviewPipeline(stages, NullLogger<ReviewPipeline>.Instance);
        }
    }

    internal sealed class UnusedProcessRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(
            IReadOnlyList<string> argv,
            string? workingDirectory,
            TimeSpan timeout,
            CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Build verification was not expected in this test.");
    }
}
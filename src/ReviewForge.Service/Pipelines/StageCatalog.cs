using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Resolve.Stages;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service;

public sealed class PipelineBuildContext(
    PipelineDefinition definition,
    ReviewRequest request,
    NativeReviewAgent agent)
{
    public PipelineDefinition Definition { get; } = definition;
    public ReviewRequest Request { get; } = request;
    public NativeReviewAgent Agent { get; } = agent;
}

public sealed class StageCatalog
{
    private readonly IPullRequestSource _Source;
    private readonly IFindingStore _Store;
    private readonly RepoCheckoutPool _CheckoutPool;
    private readonly IContextEnricher? _Enricher;
    private readonly TimeProvider _Clock;
    private readonly ILoggerFactory _LoggerFactory;
    private readonly ReviewOptions _ReviewOptions;
    private readonly ResolveOptions _ResolveOptions;
    private readonly AutoFixOptions _AutoFixOptions;
    private readonly VerifyFindingsOptions _VerifyFindingsOptions;
    private readonly FindingFixerRegistry _FixerRegistry;
    private readonly IGitOps? _GitOps;
    private readonly IProcessRunner _ProcessRunner;
    private readonly PushCredentials _PushCredentials;
    private readonly DiffBudget _DiffBudget;
    private readonly string _FindingsDir;
    private readonly IChatClientFactory _ChatClientFactory;

    public StageCatalog(
        IPullRequestSource source,
        IFindingStore store,
        RepoCheckoutPool checkoutPool,
        IContextEnricher? enricher,
        TimeProvider clock,
        ILoggerFactory loggerFactory,
        IOptions<ReviewOptions> reviewOptions,
        IOptions<ResolveOptions> resolveOptions,
        IOptions<WorkspaceOptions> workspaceOptions,
        IOptions<AutoFixOptions> autoFixOptions,
        IOptions<VerifyFindingsOptions> verifyFindingsOptions,
        IEnumerable<IFindingFixer> findingFixers,
        IGitOps? gitOps,
        IProcessRunner processRunner,
        PushCredentials pushCredentials,
        IChatClientFactory chatClientFactory)
    {
        _ChatClientFactory = chatClientFactory;
        _Source = source;
        _Store = store;
        _CheckoutPool = checkoutPool;
        _Enricher = enricher;
        _Clock = clock;
        _LoggerFactory = loggerFactory;
        _ReviewOptions = reviewOptions.Value;
        _ResolveOptions = resolveOptions.Value;
        var workspaceOptionsValue = workspaceOptions.Value;
        _AutoFixOptions = autoFixOptions.Value;
        _VerifyFindingsOptions = verifyFindingsOptions.Value;
        _FixerRegistry = new FindingFixerRegistry(findingFixers);
        _GitOps = gitOps;
        _ProcessRunner = processRunner;
        _PushCredentials = pushCredentials;
        _DiffBudget = new DiffBudget(
            _ReviewOptions.MaxDiffBytes,
            _ReviewOptions.MaxDiffBytesPerFile,
            _ReviewOptions.DiffExcludeGlobs ?? DiffBudget.Default.ExcludeGlobs);
        _FindingsDir = Path.Combine(workspaceOptionsValue.WorkDir, "findings");

        var logger = loggerFactory.CreateLogger<StageCatalog>();
        foreach (var ruleId in _AutoFixOptions.AllowedRuleIds)
        {
            if (!_FixerRegistry.TryGet(ruleId, out _))
                logger.LogWarning(
                    "AutoFix:AllowedRuleIds entry '{RuleId}' has no registered fixer — it can never match", ruleId);
        }
    }

    public IReviewStage Create(StageId id, PipelineBuildContext build)
    {
        var features = build.Definition.Features;
        return id switch
        {
            StageId.FetchPrContext => new FetchPrContextStage(
                _Source, _Store, _LoggerFactory.CreateLogger<FetchPrContextStage>()),
            StageId.ReviewGate => new ReviewGateStage(
                _Clock, _LoggerFactory.CreateLogger<ReviewGateStage>()),
            StageId.ResolveGate => new ResolveGateStage(
                _Store,
                _ResolveOptions.AllowedAuthors.ToHashSet(StringComparer.OrdinalIgnoreCase),
                _LoggerFactory.CreateLogger<ResolveGateStage>(),
                _ResolveOptions.RequireCommand),
            StageId.PrepareRepository => new PrepareRepositoryStage(
                _CheckoutPool,
                _LoggerFactory.CreateLogger<PrepareRepositoryStage>(),
                _DiffBudget,
                _Source,
                _Enricher,
                _Clock,
                checkoutMode: features.CheckoutMode,
                autoFix: _AutoFixOptions),
            StageId.ClassifyRun => new ClassifyRunStage(
                _Source, _Clock, _LoggerFactory.CreateLogger<ClassifyRunStage>()),
            StageId.EnrichContext => new EnrichContextStage(
                _Enricher, _LoggerFactory.CreateLogger<EnrichContextStage>()),
            StageId.ExecuteReasoning => new ExecuteReasoningStage(
                build.Agent,
                _ReviewOptions.MaxDiffChars,
                _ReviewOptions.MaxDiffCharsPerFile,
                _FindingsDir,
                trivialDiffSkipEnabled: _ReviewOptions.TrivialDiffSkipEnabled,
                logger: _LoggerFactory.CreateLogger<ExecuteReasoningStage>()),
            StageId.ValidateFindings => new ValidateFindingsStage(
                _LoggerFactory.CreateLogger<ValidateFindingsStage>()),
            StageId.VerifyFindings => new VerifyFindingsStage(
                build.Agent,
                _VerifyFindingsOptions,
                _LoggerFactory.CreateLogger<VerifyFindingsStage>()),
            StageId.CompareFindings => new CompareFindingsStage(_Source, _ChatClientFactory, ScribanTextTemplateRenderer.Default),
            StageId.PublishReviewSource => new PublishReviewSourceStage(_Store, _Source,
                new FindingPublisher(_Store, _Source, _Store as IFindingDecisionStore ?? throw new InvalidOperationException("Missing decision store."), _ChatClientFactory),
                (IFindingDecisionStore)_Store, _Clock),
            StageId.CompleteReviewSource => new CompleteReviewSourceStage(_Store, _Clock),
            StageId.SelectReviewFixes => new SelectReviewFixesStage(_FixerRegistry, _AutoFixOptions, _Store, _ReviewOptions.IncludeSuggestedFix, _GitOps, _PushCredentials.Pat, prepareOnly: true),
            StageId.BindReviewFixTargets => new BindReviewFixTargetsStage(_Source, _Store),
            StageId.ResumeReviewSource => new ResumeReviewSourceStage(_Source, _Store,
                new[] { StageId.BeginRun, StageId.PersistRun, StageId.TriageThreads, StageId.PublishFindings, StageId.BindReviewFixTargets, StageId.CompleteReviewSource }
                    .Select(stage => stage == StageId.PersistRun
                        ? (IReviewStage)new PersistRunStage(_Store, _Clock, _LoggerFactory.CreateLogger<PersistRunStage>())
                        : Create(stage, build)).ToArray(), _Clock),
            StageId.ContinueReviewFixes => new ContinueReviewFixesStage(_Source, _Store,
                _CheckoutPool, _GitOps, build.Agent, _PushCredentials.Pat),
            StageId.BeginRun => new BeginRunStage(
                _Store, _LoggerFactory.CreateLogger<BeginRunStage>()),
            StageId.TriageThreads => new TriageThreadsStage(
                _Source, _LoggerFactory.CreateLogger<TriageThreadsStage>(), _Store),
            StageId.PublishFindings => new PublishFindingsStage(
                _Source,
                _Store,
                _LoggerFactory.CreateLogger<PublishFindingsStage>(),
                features.CleanRunVote,
                _AutoFixOptions,
                includeSuggestedFix: _ReviewOptions.IncludeSuggestedFix),
            StageId.RecoverResolve => new RecoverResolveStage(_Source, _Store,
                _GitOps ?? throw new InvalidOperationException("IGitOps is required for resolve runs"),
                _ResolveOptions.SetFixedStatus, _PushCredentials.Pat),
            StageId.CollectComments => new CollectCommentsStage(
                _Source,
                _Store,
                _ResolveOptions.AllowedCommenters.ToHashSet(StringComparer.OrdinalIgnoreCase),
                _Clock,
                _LoggerFactory.CreateLogger<CollectCommentsStage>(),
                _ResolveOptions.RequireCommand),
            StageId.TriageComments => new TriageCommentsStage(
                build.Agent, _ResolveOptions.TriageBatchSize,
                _LoggerFactory.CreateLogger<TriageCommentsStage>()),
            StageId.PlanFixes => new PlanFixesStage(
                _ResolveOptions.MaxThreadsPerRun, _ResolveOptions.MaxWritableFiles,
                _LoggerFactory.CreateLogger<PlanFixesStage>()),
            StageId.ApplyFixes => new ApplyFixesStage(
                build.Agent, _ResolveOptions.FixPassMaxIterations,
                _LoggerFactory.CreateLogger<ApplyFixesStage>()),
            StageId.VerifyBuild => new VerifyBuildStage(
                _ProcessRunner,
                _ResolveOptions.VerifyCommand ?? [],
                TimeSpan.FromSeconds(_ResolveOptions.VerifyTimeoutSeconds),
                _ResolveOptions.CommitGranularity == ResolveCommitGranularity.Single,
                _LoggerFactory.CreateLogger<VerifyBuildStage>()),
            StageId.ResolveCommitPush => new ResolveCommitPushStage(
                _GitOps ?? throw new InvalidOperationException("IGitOps is required for resolve runs"),
                _Store,
                _ResolveOptions.CommitGranularity,
                _PushCredentials.AuthorName!,
                _PushCredentials.AuthorEmail!,
                _PushCredentials.Pat,
                _LoggerFactory.CreateLogger<ResolveCommitPushStage>(),
                _Clock),
            StageId.ReplyComments => new ReplyCommentsStage(
                _Source,
                _Store,
                _ResolveOptions.SetFixedStatus,
                _LoggerFactory.CreateLogger<ReplyCommentsStage>(), git: _GitOps, pat: _PushCredentials.Pat),
            StageId.PersistRun => new PersistRunStage(_Store, _Clock, _LoggerFactory.CreateLogger<PersistRunStage>(),
                build.Definition.Kind == RunKind.Review
                    ? new(build.Request.Kind, build.Request.Trigger.ToString(), build.Request.ForceReview, build.Request.FixThreadId,
                        build.Request.EnqueuedAt, build.Request.HeadSha, [], [], _AutoFixOptions.Enabled, features.CleanRunVote, _ReviewOptions.IncludeSuggestedFix) : null),
            _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown review stage."),
        };
    }
}

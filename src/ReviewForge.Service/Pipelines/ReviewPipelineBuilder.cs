using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service;

public interface IPipelineBuilder
{
    ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null);
}

public sealed class ReviewPipelineBuilder(
    IOptions<ReviewOptions> reviewOptions,
    IOptions<ResolveOptions> resolveOptions,
    IOptions<VerifyFindingsOptions> verifyFindingsOptions,
    AutoFixOptions autoFixOptions,
    IGitOps? gitOps,
    AgentFactory agentFactory,
    StageCatalog stageCatalog,
    ResolveContextInitializer resolveContextInitializer,
    ILoggerFactory loggerFactory,
    IFindingStore store,
    TimeProvider? clock = null) : IPipelineBuilder
{
    public ReviewPipeline Build(RunKind kind, ReviewRequest request, ReviewContext context, IRunProgress? progress = null)
    {
        if (request.Kind != kind)
            throw new ArgumentException("The requested run kind does not match the pipeline kind.", nameof(kind));

        if (request.FixThreadId is <= 0 || (request.FixThreadId is not null && kind != RunKind.Review))
            throw new ArgumentException("Exact /fixit scope is supported only for ordinary reviews.", nameof(request));
        context.FixThreadId = request.FixThreadId;
        var definition = context.ResumeSourcePublication
            ? new PipelineDefinition(RunKind.Review, [StageId.PublishReviewSource, StageId.ContinueReviewFixes], new(CheckoutMode.Pooled, false, false, null))
            : kind switch
        {
            RunKind.Review => Pipelines.Review(
                reviewOptions.Value,
                autoFixOptions,
                verifyFindingsOptions.Value,
                gitOps is not null),
            RunKind.ReviewDraft => Pipelines.ReviewDraft(verifyFindingsOptions.Value),
            RunKind.Resolve => Pipelines.Resolve(resolveOptions.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown run kind."),
        };

        if (context.ResumeSourcePublication)
        {
            var source = context.SourcePublication ?? throw new InvalidOperationException("Missing source recovery authority.");
            if (source.Format != 2 || source.Snapshot.Request is not { AutomaticFixesEnabled: not null, Kind: RunKind.Review })
                throw new InvalidOperationException("Unknown source recovery format or policy.");
            context.Fetch = new() { PullRequest = source.Snapshot.PullRequest, CurrentUser = source.Snapshot.User,
                ChangedFileManifest = source.Snapshot.ChangedFileManifest ?? [] };
            context.Reasoning = new() { Result = new() { Narrative = source.Snapshot.Narrative,
                Findings = source.Snapshot.Run.Findings.Select(f => FindingEligibility.ReadPayload(f.FindingJson)).OfType<RichFinding>().ToArray(),
                Uncertainties = source.Snapshot.Uncertainties, RuleBookVersion = source.Snapshot.RuleBookVersion,
                ReviewDepth = source.Snapshot.ReviewDepth ?? "agentic tool loop" } };
            context.Classification = new() { Kind = source.Snapshot.Run.Kind };
            context.FixThreadId = source.Snapshot.Request.FixThreadId;
        }
        if (context.ResumeFixContinuation && context.FixContinuation?.Selection.SourceReview is { } frozen)
        {
            context.Fetch = new() { PullRequest = frozen.PullRequest, CurrentUser = frozen.User };
            context.Validation = new() { AcceptedFindings = frozen.Findings };
            context.Reasoning = new() { Result = new() { Narrative = frozen.Narrative,
                Findings = frozen.Findings, Uncertainties = frozen.Uncertainties } };
            context.Classification = new() { Kind = frozen.Run.Kind };
            context.Triage = new() { UnansweredThreads = frozen.UnansweredThreadIds, Plan = frozen.ThreadOperations };
            context.AutoFix = new() { FixCommandReplies = frozen.CommandReplies.Select(reply => (reply.ThreadId, reply.Text)).ToArray() };
            var resumeStages = context.SourceReviewPersisted && context.FixContinuation.SourceDeliveriesComplete
                ? new[] { StageId.ContinueReviewFixes }
                : new[] { StageId.ResumeReviewSource, StageId.ContinueReviewFixes };
            definition = definition with { Stages = resumeStages };
        }

        progress?.DefinitionLoaded(definition.Stages);
        context.PlannedStages = definition.Stages.Select(id => id.ToString()).ToArray();

        if (kind == RunKind.Resolve)
            resolveContextInitializer.Initialize(request, context);

        var build = new PipelineBuildContext(definition, request, agentFactory.Create());
        var stages = definition.Stages.Select(id =>
        {
            var stage = stageCatalog.Create(id, build);
            return new ProgressStage(id, stage, progress, store, clock);
        });
        return new ReviewPipeline(stages, loggerFactory.CreateLogger<ReviewPipeline>());
    }
}
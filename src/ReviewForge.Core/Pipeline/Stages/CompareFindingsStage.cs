using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Applies discussion assessments to the pipeline without advancing its processed-comment snapshot.</summary>
public sealed class CompareFindingsStage(IPullRequestSource source, IChatClientFactory chatFactory,
    ITextTemplateRenderer renderer) : IReviewStage
{
    public string Name => "compare-findings";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var candidates = ctx.Validation.AcceptedFindings;
        if (candidates.Count == 0) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        var threads = await source.GetThreadsAsync(ctx.Pr, timeout.Token).ConfigureAwait(false);
        var compared = await new FindingComparer(chatFactory, renderer).CompareAsync(candidates, threads,
            ctx.RequirePullRequest().SourceCommitSha, timeout.Token,
            usage => ctx.RecordUsage("CompareFindings", usage)).ConfigureAwait(false);
        timeout.Token.ThrowIfCancellationRequested();
        ctx.ComparisonThreads = threads;
        for (var i = 0; i < candidates.Count; i++)
            ctx.ObserveComparison(candidates[i], compared[i].Comparison!);
    }
}

using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;

namespace ReviewForge.Service;

/// <summary>Publication always compares the whole candidate set before the first write.
/// The same comparison stage is also registered in unattended review pipelines.</summary>
public sealed class PublishPipeline(CompareFindingsStage comparison, ILogger<ReviewPipeline> logger)
{
    public Task<ReviewContext> RunAsync(ReviewContext context, IReviewStage publication, CancellationToken ct)
        => new ReviewPipeline([comparison, publication], logger).RunAsync(context, ct);

    public Task CheckAsync(ReviewContext context, CancellationToken ct)
        => new ReviewPipeline([comparison], logger).RunAsync(context, ct);
}

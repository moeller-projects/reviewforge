using Microsoft.Extensions.Options;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Transcripts;

namespace ReviewForge.Service;

/// <summary>Publication always compares the whole candidate set before the first write.
/// The same comparison stage is also registered in unattended review pipelines.</summary>
public sealed class PublishPipeline(CompareFindingsStage comparison, ILogger<ReviewPipeline> logger,
    ISessionTranscriptStore transcripts, IOptions<SessionTranscriptOptions> transcriptOptions, TimeProvider clock)
{
    public async Task<ReviewContext> RunAsync(ReviewContext context, IReviewStage publication, CancellationToken ct)
    {
        await CheckAsync(context, ct).ConfigureAwait(false);
        return await new ReviewPipeline([publication], logger).RunAsync(context, ct).ConfigureAwait(false);
    }

    public async Task CheckAsync(ReviewContext context, CancellationToken ct)
    {
        var options = transcriptOptions.Value;
        context.Transcript = new RunTranscriptCollector(context.RunId, options.CaptureLimits());
        try { await new ReviewPipeline([comparison], logger).RunAsync(context, ct).ConfigureAwait(false); }
        finally
        {
            var now = clock.GetUtcNow();
            // Action capture must finish before publication, even after a browser disconnect.
            using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await transcripts.AppendTranscriptAsync(context.Transcript.Snapshot(now, now.AddDays(options.RetentionDays)), audit.Token).ConfigureAwait(false);
        }
    }
}

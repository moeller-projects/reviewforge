using Microsoft.Extensions.Options;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Service;

public sealed class AgentFactory(
    IChatClientFactory chatClientFactory,
    IOptions<ReviewOptions> options,
    ILoggerFactory loggerFactory)
{
    public NativeReviewAgent Create()
    {
        var review = options.Value;
        return new NativeReviewAgent(chatClientFactory, new AgentOptions
        {
            CompactionTokenThreshold = review.CompactionTokenThreshold,
            MaxIterations = review.MaxIterations,
            PromptOverridePath = review.PromptOverridePath,
            RuleSetsPath = review.RuleSetsPath,
            DebugLogging = review.AgentDebugLogging,
            GrepMaxMs = review.GrepMaxMs,
            GrepMaxLines = review.GrepMaxLines,
        }, loggerFactory.CreateLogger<NativeReviewAgent>());
    }
}

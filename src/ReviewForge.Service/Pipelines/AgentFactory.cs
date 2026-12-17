using Microsoft.Extensions.Options;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Service;

public sealed class AgentFactory(
    IChatClientFactory chatClientFactory,
    IOptions<ReviewOptions> options,
    ILoggerFactory loggerFactory,
    IExternalRepositoryCache? externalRepositories = null,
    IAgentTraceWriter? traceWriter = null)
{
    public NativeReviewAgent Create(PrKey? currentPr = null, Func<string?>? canonicalRepositoryId = null)
    {
        var review = options.Value;
        var agentOptions = new AgentOptions
        {
            CompactionTokenThreshold = review.CompactionTokenThreshold,
            MaxToolRounds = review.MaxToolRounds,
            PromptOverridePath = review.PromptOverridePath,
            RuleSetsPath = review.RuleSetsPath,
            DebugLogging = review.AgentDebugLogging,
            GrepMaxMs = review.GrepMaxMs,
            GrepMaxLines = review.GrepMaxLines,
        };
        return new NativeReviewAgent(chatClientFactory, agentOptions, loggerFactory.CreateLogger<NativeReviewAgent>(),
            externalRepositories: externalRepositories is not null && currentPr is not null
                ? new ExternalRepositoryTools(externalRepositories, currentPr, agentOptions, canonicalRepositoryId) : null,
            traceWriter: traceWriter);
    }
}

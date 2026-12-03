using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Templates;
using ReviewForge.Testing;

namespace ReviewForge.Service.Tests;

internal static class PublicationTestFactory
{
    public static CompareFindingsStage Comparison(IPullRequestSource source, IFindingDuplicateStore store,
        IChatClientFactory? chat = null) => new(source, chat ?? new FakeChatClientFactory(new ScriptedChatClient()),
        ScribanTextTemplateRenderer.Default, store);
    public static PublishPipeline Create(IPullRequestSource source, FakeFindingStore store)
        => new(Comparison(source, store), NullLogger<ReviewPipeline>.Instance, store,
            Options.Create(new SessionTranscriptOptions()), TimeProvider.System);
}

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ReviewForge.Core.AutoFix;
using ReviewForge.Core.Pipeline;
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
        VerifyFindingsOptions? verifyFindings = null)
    {
        var reviewOptions = Options.Create(review ?? new ReviewOptions());
        var resolveValue = resolve ?? new ResolveOptions();
        resolveValue.CommitAuthorName ??= "ReviewForge";
        resolveValue.CommitAuthorEmail ??= "bot@example.test";
        var resolveOptions = Options.Create(resolveValue);
        var autoFixOptions = autoFix ?? new AutoFixOptions();
        var verifyOptions = Options.Create(verifyFindings ?? new VerifyFindingsOptions());
        var workspaceOptions = Options.Create(new WorkspaceOptions {WorkDir = workDir});
        var checkoutPool = new RepoCheckoutPool(git, new FakeWorkspaceFs(), workDir);
        var loggerFactory = NullLoggerFactory.Instance;
        var credentials = new PushCredentials("test-pat", resolveValue.CommitAuthorName, resolveValue.CommitAuthorEmail);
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
            findingFixers ?? [],
            git,
            new UnusedProcessRunner(),
            credentials,
            chatClientFactory);
        var agentFactory = new AgentFactory(chatClientFactory, reviewOptions, loggerFactory);
        return new ReviewPipelineBuilder(
            reviewOptions,
            resolveOptions,
            verifyOptions,
            agentFactory,
            catalog,
            new ResolveContextInitializer(),
            loggerFactory,
            store);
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
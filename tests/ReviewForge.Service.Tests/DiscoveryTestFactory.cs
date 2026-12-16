using Microsoft.Extensions.Logging;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Service.Tests;

/// <summary>Composes real discovery components over the shared fakes used by sweep-level tests.</summary>
internal static class DiscoveryTestFactory
{
    public static DiscoveryService Create(
        IPullRequestSource source, IFindingStore store, IReviewQueue queue, RunTracker tracker,
        InFlightClaims claims, DiscoveryOptions options, RetentionOptions retention,
        RepoCheckoutPool? pool = null, ILogger<DiscoveryService>? logger = null, TimeProvider? clock = null,
        ResolveOptions? resolveOptions = null, ResolvePushRecoveryService? resolvePushRecovery = null)
        => new(source, store, new DiscoveryCandidateEvaluator(source, store, claims, options, resolveOptions, clock),
            new DiscoveryRunScheduler(source, queue, tracker, claims, options, clock: clock),
            new DiscoveryWarmup(options, pool), options, retention, logger, clock, resolvePushRecovery);
}

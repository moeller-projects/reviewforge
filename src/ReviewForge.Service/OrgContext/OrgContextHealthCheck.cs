using Microsoft.Extensions.Diagnostics.HealthChecks;
using ReviewForge.Core.OrgContext;

namespace ReviewForge.Service.OrgContext;

/// <summary>Organization context is optional evidence, never a readiness dependency.</summary>
public sealed class OrgContextHealthCheck(OrgManifestStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var manifest = await store.LoadAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var missing = manifest.GeneratedAt == DateTimeOffset.MinValue;
            return HealthCheckResult.Healthy(missing ? "Organization manifest not yet generated." : "Organization manifest loaded.",
                new Dictionary<string, object>
                {
                    ["generatedAt"] = missing ? null! : manifest.GeneratedAt,
                    ["age"] = missing ? null! : DateTimeOffset.UtcNow - manifest.GeneratedAt,
                    ["version"] = manifest.Version,
                    ["synced"] = manifest.Entries.Count(e => e.State == OrgSyncState.Synced),
                    ["stale"] = manifest.Entries.Count(e => e.State == OrgSyncState.Stale)
                });
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return HealthCheckResult.Healthy("Organization manifest unavailable; optional context is not ready.",
                new Dictionary<string, object> { ["error"] = ex.GetType().Name });
        }
    }
}

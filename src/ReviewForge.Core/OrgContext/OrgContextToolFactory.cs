using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.OrgContext;

/// <summary>Loads one immutable manifest snapshot per review pass, never per tool invocation.</summary>
public sealed class OrgContextToolFactory(
    OrgManifestStore store, IOrgCodeSearch search, IGitOps git, string workspaceRoot,
    OrgContextPolicy policy, int readMaxLines = 200)
{
    public async Task<OrgContextTools?> CreateAsync(ReviewContext context, CancellationToken ct)
    {
        if (!policy.Enabled) return null;
        context.OrgManifest ??= await store.LoadAsync(ct);
        if (!policy.ToolsEnabled) return null;
        return new(search, git, context.OrgManifest, workspaceRoot, context.Pr.RepositoryId, policy, context.OrgContextUsage, readMaxLines);
    }
}

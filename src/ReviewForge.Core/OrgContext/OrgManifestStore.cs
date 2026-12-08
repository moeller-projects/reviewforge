using System.Text.Json;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.OrgContext;

/// <summary>Atomic manifest snapshots. One host sync writer; readers only see complete versions.</summary>
public sealed class OrgManifestStore(IWorkspaceFs fs, string workspaceRoot)
{
    private readonly string _Path = Path.Combine(workspaceRoot, "org", "manifest.json");
    private readonly SemaphoreSlim _Writer = new(1, 1);

    public async Task<OrgManifest> LoadAsync(CancellationToken ct)
    {
        if (!fs.FileExists(_Path)) return OrgManifest.Empty;
        var manifest = JsonSerializer.Deserialize<OrgManifest>(await fs.ReadAllTextAsync(_Path, ct))
            ?? throw new JsonException("Organization manifest is null.");
        if (manifest.Entries is null || manifest.Version < 0 || manifest.Entries.Any(e => e is null))
            throw new JsonException("Organization manifest is invalid.");
        return manifest;
    }

    public async Task<OrgManifest> SaveAsync(OrgManifest manifest, CancellationToken ct)
    {
        await _Writer.WaitAsync(ct);
        try
        {
            fs.CreateDirectory(Path.GetDirectoryName(_Path)!);
            var current = await LoadAsync(ct);
            var next = manifest with { Version = checked(Math.Max(current.Version, manifest.Version) + 1), GeneratedAt = DateTimeOffset.UtcNow };
            await fs.WriteAllTextAsync(_Path + ".tmp", JsonSerializer.Serialize(next), ct);
            fs.MoveFile(_Path + ".tmp", _Path, overwrite: true);
            return next;
        }
        finally { _Writer.Release(); }
    }
}

using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakeOrgCodeSearch : IOrgCodeSearch
{
    public List<(OrgSearchQuery Query, OrgManifest Pinned)> Calls { get; } = [];
    public OrgSearchResult Result { get; set; } = new([], false, null);
    public Exception? ThrowOnSearch { get; set; }

    public Task<OrgSearchResult> SearchAsync(OrgSearchQuery query, OrgManifest pinned, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        Calls.Add((query, pinned));
        return ThrowOnSearch is { } error ? Task.FromException<OrgSearchResult>(error) : Task.FromResult(Result);
    }
}

using System.Collections.Concurrent;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Core.OrgContext;

/// <summary>Per-run, thread-safe counts; no queries, source text or conversations are retained.</summary>
public sealed class OrgContextUsage
{
    private int _Searches, _Reads, _Hits, _Dropped;
    private readonly ConcurrentDictionary<string, byte> _ReposRead = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _ReposCited = new(StringComparer.Ordinal);
    public int Searches => Volatile.Read(ref _Searches);
    public int Reads => Volatile.Read(ref _Reads);
    public int Hits => Volatile.Read(ref _Hits);
    public int Dropped => Volatile.Read(ref _Dropped);
    public bool TrySearch(int limit) => Interlocked.Increment(ref _Searches) <= limit;
    public bool TryRead(int limit) => Interlocked.Increment(ref _Reads) <= limit;
    public void AddHit() => Interlocked.Increment(ref _Hits);
    public void AddDropped() { Interlocked.Increment(ref _Dropped); OrgContextTelemetry.DroppedChanged.Add(1); }
    public void RecordRead(OrgManifestEntry entry) => _ReposRead.TryAdd(PromptText.Clean($"{entry.ProjectName}/{entry.RepositoryName}"), 0);

    public void CaptureCitations(ReviewResult result)
    {
        var prose = string.Join('\n', result.Findings.Select(f => f.Description + "\n" + f.Suggestion)
            .Concat(result.Uncertainties.Select(u => u.Context + "\n" + u.Question))
            .Append(result.Narrative.ReviewSummary).Append(result.Narrative.VerificationSummary));
        foreach (var name in _ReposRead.Keys)
            if (prose.Contains($"org:{name}:", StringComparison.Ordinal)) _ReposCited.TryAdd(name, 0);
    }

    public OrgContextDiagnostic Snapshot(OrgManifest manifest)
        => new(manifest.Version, manifest.GeneratedAt, Searches, Hits, Dropped,
            _ReposCited.Keys.Order(StringComparer.Ordinal).ToArray(), Reads, _ReposRead.Keys.Order(StringComparer.Ordinal).ToArray());
}

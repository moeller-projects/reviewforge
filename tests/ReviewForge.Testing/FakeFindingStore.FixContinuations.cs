using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public partial class FakeFindingStore : IFixContinuationStore
{
    private readonly Dictionary<Guid, FixContinuation> _FixContinuations = [];
    public bool ThrowOnFixContinuationRead { get; set; }
    public bool ThrowOnFixContinuationWrite { get; set; }
    public Action<FixContinuation>? AfterFixContinuationAdvance { get; set; }
    public Action<FixContinuation>? AfterFixContinuationCreate { get; set; }

    private static FixContinuation Detach(FixContinuation checkpoint)
        => checkpoint.Selection.SourceReview is null && checkpoint.Selection.SourcePublicationRunId is null ? checkpoint
            : JsonSerializer.Deserialize<FixContinuation>(JsonSerializer.Serialize(checkpoint))!;

    public Task<FixContinuation?> GetFixContinuationAsync(Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnFixContinuationRead) throw new InvalidOperationException("fix continuation read failed");
        lock (Runs)
        {
            if (!_FixContinuations.TryGetValue(runId, out var saved)) return Task.FromResult<FixContinuation?>(null);
            saved.Selection.ValidateSourceReference(_SourcePublications.GetValueOrDefault(runId));
            return Task.FromResult<FixContinuation?>(Detach(saved));
        }
    }

    public Task<FixContinuation> CreateFixContinuationAsync(FixContinuationSelection selection, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnFixContinuationWrite) throw new InvalidOperationException("fix continuation write failed");
        var initial = Detach(FixContinuation.Create(selection));
        lock (Runs)
        {
            selection.ValidateSourceReference(_SourcePublications.GetValueOrDefault(selection.RunId));
            if (selection.SourceReview is not null && _SourcePublications.ContainsKey(selection.RunId))
                throw new InvalidOperationException("Run-owned source authority cannot coexist with legacy source work.");
            if (_FixContinuations.TryGetValue(selection.RunId, out var current))
            {
                if (JsonSerializer.Serialize(current.Selection) != JsonSerializer.Serialize(selection))
                    throw new InvalidOperationException("Fix continuation selection is immutable.");
                return Task.FromResult(Detach(current));
            }
            _FixContinuations.Add(selection.RunId, initial);
            AfterFixContinuationCreate?.Invoke(Detach(initial));
            return Task.FromResult(Detach(initial));
        }
    }

    public Task<FixContinuation> AdvanceFixContinuationAsync(Guid runId, long expectedRevision, string key,
        FixContinuationProgress next, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnFixContinuationWrite) throw new InvalidOperationException("fix continuation write failed");
        lock (Runs)
        {
            if (!_FixContinuations.TryGetValue(runId, out var current))
                throw new InvalidOperationException("Fix continuation does not exist.");
            var advanced = current.Advance(expectedRevision, key, next);
            _FixContinuations[runId] = Detach(advanced);
            AfterFixContinuationAdvance?.Invoke(Detach(advanced));
            return Task.FromResult(Detach(advanced));
        }
    }
}

using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakeFindingDuplicateStore(IFindingStore? runs = null) : IFindingDuplicateStore
{
    public IFindingStore Runs { get; } = runs ?? new FakeFindingStore();
    public bool ThrowOnSave { get; set; }
    public bool ThrowOnRead { get; set; }
    private readonly Dictionary<(Guid, string, string), FindingDuplicateAssessment> _Assessments = [];
    private readonly Dictionary<(Guid, string, string), FindingDuplicateOverride> _Overrides = [];
    private readonly object _Lock = new();

    public Task<IReadOnlyList<FindingDuplicateAssessment>> GetAssessmentsAsync(Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnRead) throw new InvalidOperationException("Duplicate store read failed.");
        lock (_Lock)
            return Task.FromResult<IReadOnlyList<FindingDuplicateAssessment>>(_Assessments.Values
                .Where(a => a.RunId == runId).OrderBy(a => a.FindingId).ThenBy(a => a.HeadSha)
                .Select(a => a with { ThreadIds = a.ThreadIds.ToArray() }).ToArray());
    }

    public Task<IReadOnlyList<FindingDuplicateOverride>> GetOverridesAsync(Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnRead) throw new InvalidOperationException("Duplicate store read failed.");
        lock (_Lock)
            return Task.FromResult<IReadOnlyList<FindingDuplicateOverride>>(_Overrides.Values
                .Where(a => a.RunId == runId).OrderBy(a => a.FindingId).ThenBy(a => a.HeadSha).ToArray());
    }

    public async Task SaveAssessmentsAsync(IReadOnlyList<FindingDuplicateAssessment> assessments, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assessments);
        if (ThrowOnSave) throw new InvalidOperationException("Duplicate store write failed.");
        foreach (var value in assessments)
        {
            await ValidateHeadAsync(value.RunId, value.HeadSha, ct);
            ArgumentException.ThrowIfNullOrWhiteSpace(value.FindingId);
            ArgumentNullException.ThrowIfNull(value.ThreadIds);
            ArgumentNullException.ThrowIfNull(value.Reason);
            if (!Enum.IsDefined(value.Status)) throw new ArgumentOutOfRangeException(nameof(assessments));
        }
        lock (_Lock)
            foreach (var value in assessments)
                _Assessments[(value.RunId, value.FindingId, value.HeadSha)] = value with { ThreadIds = value.ThreadIds.ToArray() };
    }

    public async Task SaveOverrideAsync(FindingDuplicateOverride value, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ThrowOnSave) throw new InvalidOperationException("Duplicate store write failed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(value.FindingId);
        ArgumentException.ThrowIfNullOrWhiteSpace(value.Actor);
        await ValidateHeadAsync(value.RunId, value.HeadSha, ct);
        lock (_Lock) _Overrides[(value.RunId, value.FindingId, value.HeadSha)] = value;
    }

    private async Task ValidateHeadAsync(Guid runId, string headSha, CancellationToken ct)
    {
        var run = await Runs.GetRunAsync(runId, ct);
        if (run is null || !string.Equals(run.HeadSha, headSha, StringComparison.Ordinal))
            throw new ArgumentException("Duplicate assessment run or revision does not match a stored run.");
    }
}

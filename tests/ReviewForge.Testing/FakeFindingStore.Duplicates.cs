using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public partial class FakeFindingStore : IFindingDuplicateStore
{
    private FakeFindingDuplicateStore? _Duplicates;
    private FakeFindingDuplicateStore Duplicates => _Duplicates ??= new(this);
    public Task<IReadOnlyList<FindingDuplicateAssessment>> GetAssessmentsAsync(Guid runId, CancellationToken ct)
        => Duplicates.GetAssessmentsAsync(runId, ct);
    public Task SaveAssessmentsAsync(IReadOnlyList<FindingDuplicateAssessment> assessments, CancellationToken ct)
        => Duplicates.SaveAssessmentsAsync(assessments, ct);
    public Task<IReadOnlyList<FindingDuplicateOverride>> GetOverridesAsync(Guid runId, CancellationToken ct)
        => Duplicates.GetOverridesAsync(runId, ct);
    public Task SaveOverrideAsync(FindingDuplicateOverride value, CancellationToken ct)
        => Duplicates.SaveOverrideAsync(value, ct);
}

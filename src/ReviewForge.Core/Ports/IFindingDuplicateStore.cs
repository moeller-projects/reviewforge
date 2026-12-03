using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Ports;

/// <summary>Head-scoped duplicate assessments and independent explicit publication overrides.</summary>
public interface IFindingDuplicateStore
{
    Task<IReadOnlyList<FindingDuplicateAssessment>> GetAssessmentsAsync(Guid runId, CancellationToken ct);
    Task SaveAssessmentsAsync(IReadOnlyList<FindingDuplicateAssessment> assessments, CancellationToken ct);
    Task<IReadOnlyList<FindingDuplicateOverride>> GetOverridesAsync(Guid runId, CancellationToken ct);
    Task SaveOverrideAsync(FindingDuplicateOverride value, CancellationToken ct);
}

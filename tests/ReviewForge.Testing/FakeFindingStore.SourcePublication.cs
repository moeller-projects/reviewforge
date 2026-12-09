using System.Text.Json;
using ReviewForge.Core.Domain;

namespace ReviewForge.Testing;

public partial class FakeFindingStore
{
    private readonly Dictionary<Guid, SourcePublicationEnvelope> _SourcePublications = [];

    public Task<SourcePublicationEnvelope?> GetSourcePublicationAsync(Guid runId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Runs)
        {
            if (!_SourcePublications.TryGetValue(runId, out var current)) return Task.FromResult<SourcePublicationEnvelope?>(null);
            current.ValidateStoredRun(Runs.Single(r => r.Id == runId));
            return Task.FromResult<SourcePublicationEnvelope?>(current.Copy());
        }
    }

    public Task<SourcePublicationEnvelope> CreateSourcePublicationAsync(SourcePublicationEnvelope envelope, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        envelope.Validate();
        envelope = envelope.Copy();
        if (envelope.Revision != 0 || JsonSerializer.Serialize(envelope.Progress)
            != JsonSerializer.Serialize(envelope.Initial().Progress))
            throw new ArgumentException("Source publication must start at its initial revision.");
        lock (Runs)
        {
            var run = Runs.Single(r => r.Id == envelope.RunId);
            envelope.ValidateStoredRun(run);
            if (_SourcePublications.TryGetValue(envelope.RunId, out var existing))
            {
                if (!existing.SameSnapshot(envelope)) throw new InvalidOperationException("Source publication snapshot is immutable.");
                return Task.FromResult(existing.Copy());
            }
            if (run.CompletedAt is not null || run.Success || _FixContinuations.GetValueOrDefault(envelope.RunId)?.Selection.SourceReview is not null)
                throw new InvalidOperationException("Cannot backfill source publication authority onto completed or legacy source work.");
            ValidateSourceBindings(envelope, run);
            _SourcePublications.Add(envelope.RunId, envelope);
            return Task.FromResult(envelope.Copy());
        }
    }

    private void ValidateSourceBindings(SourcePublicationEnvelope envelope, ReviewRun run)
    {
        foreach (var binding in envelope.FindingBindings)
        {
            var row = run.Findings.Single(f => f.DedupeKey == binding.Intent.DedupeKey);
            if (row.PublicationAttempted || row.Published || row.PublicationRetiredReason is not null
                || run.FindingObservations!.Any(o => o.DedupeKey == binding.Intent.DedupeKey && (o.PublicationAttempted || o.NewlyPosted))
                || row.PublicationIntent is { } original && original != binding.Intent)
                throw new InvalidOperationException("Cannot replace existing source finding operations.");
            var decision = _FindingDecisions.Where(d => d.RunId == envelope.RunId && d.FindingId == binding.Intent.FindingId).MaxBy(d => d.Version);
            if (decision is null || decision.Version != binding.DecisionVersion || decision.Origin != binding.DecisionOrigin
                || decision.Actor != binding.DecisionActor || decision.State != FindingDecisionState.Approved || decision.HeadSha != run.HeadSha)
                throw new InvalidOperationException("Source publication decision binding changed.");
        }
    }

    public Task<SourcePublicationEnvelope> AdvanceSourcePublicationAsync(Guid runId, long expectedRevision,
        SourcePublicationProgress progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (Runs)
        {
            if (!_SourcePublications.TryGetValue(runId, out var current)) throw new InvalidOperationException("Source publication envelope is missing.");
            var run = Runs.Single(r => r.Id == runId);
            current.ValidateStoredRun(run);
            var advanced = current.Advance(expectedRevision, progress);
            if (!current.PlanFrozen && advanced.PlanFrozen) ValidateSourceBindings(advanced, run);
            if (advanced.Progress.SourceReviewPersisted && run.CompletedAt is null)
                throw new InvalidOperationException("Source review has not reached durable completion.");
            if (advanced.IsComplete && advanced.FindingBindings.Any(b => !run.Findings.Any(f => f.DedupeKey == b.Intent.DedupeKey
                && f.PublicationIntent == b.Intent && (f.Published || f.PublicationRetiredReason is not null))))
                throw new InvalidOperationException("Source finding output is pending.");
            _SourcePublications[runId] = advanced;
            return Task.FromResult(advanced.Copy());
        }
    }
}

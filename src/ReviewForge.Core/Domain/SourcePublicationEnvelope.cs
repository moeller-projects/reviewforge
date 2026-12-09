using System.Text.Json;

namespace ReviewForge.Core.Domain;

/// <summary>Original review inputs only. Finding attempts and receipts remain on the finding rows.</summary>
public sealed record SourcePublicationSnapshot(ReviewRun Run, PullRequest PullRequest, CurrentUser User,
    ReviewNarrative Narrative, ReviewUncertainty[] Uncertainties, int[] RequiredCriteriaIds,
    FixSourceWrite[] Writes, SourceFindingBinding[] Findings);

public sealed record SourceFindingBinding(FindingPublicationIntent Intent, long DecisionVersion,
    DecisionOrigin DecisionOrigin, string DecisionActor);

public sealed record SourcePublicationProgress(bool DraftReady, bool SourceReviewPersisted, bool SourceCompleted,
    FixSourceDelivery[] Deliveries, string? SummaryBody = null, bool SummaryAttempted = false, int? SummaryThreadId = null,
    bool SourceSuperseded = false);

/// <summary>Run-owned source authority, independent of fix selection. Not activated for legacy PR08 checkpoints.</summary>
public sealed record SourcePublicationEnvelope(int Format, long Revision, SourcePublicationSnapshot Snapshot,
    SourcePublicationProgress Progress)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public Guid RunId => Snapshot.Run.Id;
    public bool IsComplete => Progress.SourceCompleted && Progress.SourceReviewPersisted && DeliveriesComplete;
    private bool DeliveriesComplete => (Snapshot.Run.Pipeline == nameof(RunKind.ReviewDraft)
        || Progress.SummaryThreadId is not null || Progress.SourceSuperseded && !Progress.SummaryAttempted) && Snapshot.Writes.All(w =>
        Progress.Deliveries.Any(d => d.Id == w.Id && (w.Body is null || d.ReplyDelivered || d.ReplySuperseded)
            && (w.Status is null || d.StatusSettled)));

    public static SourcePublicationEnvelope Create(SourcePublicationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Writes is null) throw new ArgumentException("Missing source delivery plan.");
        var envelope = new SourcePublicationEnvelope(1, 0, snapshot, new(true, false, false,
            snapshot.Writes.Select(w => new FixSourceDelivery(w.Id)).ToArray()));
        envelope.Validate();
        return envelope.Copy();
    }

    // Serialization is also the store boundary: no caller-owned arrays, dictionaries or mutable RichFinding instances escape.
    public SourcePublicationEnvelope Copy() => JsonSerializer.Deserialize<SourcePublicationEnvelope>(
        JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
    public bool SameSnapshot(SourcePublicationEnvelope other) => Format == other.Format &&
        JsonSerializer.Serialize(Snapshot, JsonOptions) == JsonSerializer.Serialize(other.Snapshot, JsonOptions);

    public void ValidateStoredRun(ReviewRun run)
    {
        Validate();
        static string? Payload(string? json) => json is null ? null : JsonSerializer.Serialize(
            FindingEligibility.ReadPayload(json)! with { Comparison = null }, JsonOptions);
        static ReviewRun Immutable(ReviewRun r) => r with
        {
            Success = false, CompletedAt = null, Diagnostics = null,
            Findings = r.Findings.Select(f => f with { ThreadId = null, Published = false, PublicationAttempted = false,
                PublicationIntent = null, PublicationRetiredReason = null, FindingJson = Payload(f.FindingJson) }).ToArray(),
            FindingObservations = r.FindingObservations?.Select(o => o with { Comparison = null, NewlyPosted = false, PublicationAttempted = false }).ToArray(),
        };
        if (JsonSerializer.Serialize(Immutable(run), JsonOptions) != JsonSerializer.Serialize(Immutable(Snapshot.Run), JsonOptions))
            throw new InvalidOperationException("Source publication conflicts with stored run identity or immutable payload.");
    }

    public void Validate()
    {
        if (Format != 1 || Revision < 0 || Snapshot is not { Run: { } run, PullRequest: { } pr, User: { } user }
            || run.Id == Guid.Empty || run.Pr is null || string.IsNullOrWhiteSpace(run.Pr.Org)
            || string.IsNullOrWhiteSpace(run.Pr.Project) || string.IsNullOrWhiteSpace(run.Pr.RepositoryId) || run.Pr.PrId <= 0
            || string.IsNullOrWhiteSpace(run.HeadSha) || !Enum.IsDefined(run.Kind) || run.StartedAt == default || run.CompletedAt is not null || run.Success
            || run.Diagnostics is not null || run.Findings is null || run.FindingObservations is null
            || run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft))
            || pr.Id != run.Pr.PrId || pr.SourceCommitSha != run.HeadSha || pr.IsDraft || string.IsNullOrWhiteSpace(pr.CreatorId)
            || !Uri.TryCreate(pr.CloneUrl, UriKind.Absolute, out var clone) || clone.UserInfo.Length != 0 || clone.Query.Length != 0 || clone.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(user.Id) || Snapshot.Narrative is null || Snapshot.Uncertainties is null
            || Snapshot.RequiredCriteriaIds is null || Snapshot.RequiredCriteriaIds.Any(id => id <= 0)
            || Snapshot.Writes is null || Snapshot.Findings is null || Progress is null || !Progress.DraftReady)
            throw new ArgumentException("Malformed source publication snapshot or version.");
        if (run.Findings.Select(f => f.DedupeKey).Distinct(StringComparer.Ordinal).Count() != run.Findings.Count
            || run.FindingObservations.Select(o => o.Id).Distinct().Count() != run.FindingObservations.Count
            || run.Findings.Any(f => string.IsNullOrWhiteSpace(f.DedupeKey))
            || run.FindingObservations.Any(o => o.Id == Guid.Empty || !Enum.IsDefined(o.Origin)
                || !Enum.IsDefined(o.Validation) || !Enum.IsDefined(o.Verification))
            || Snapshot.Findings.Select(f => f.Intent.FindingId).Distinct(StringComparer.Ordinal).Count() != Snapshot.Findings.Length)
            throw new ArgumentException("Duplicate source publication identity.");
        SourcePublicationValidation.Validate(Snapshot.Writes, Snapshot.Findings.ToDictionary(f => f.Intent.DedupeKey, f => f.Intent.Target));
        static bool ValidComment(FixSourceComment c) => !string.IsNullOrWhiteSpace(c.AuthorId) && Enum.IsDefined(c.Origin)
            && c.PublishedAt != default && c.BodyHash is { Length: 64 } && c.BodyHash.All(Uri.IsHexDigit);
        if (Snapshot.Writes.Any(w => !ValidComment(w.Root) || w.ExpectedHuman is { } human && !ValidComment(human)
            || w.Anchor is not null && !FixContinuationSelection.ValidAnchor(w.Anchor)))
            throw new ArgumentException("Malformed source target fingerprint or anchor.");
        foreach (var binding in Snapshot.Findings)
        {
            binding.Intent.Validate();
            var decision = FindingDecision.Restore(run.Id, binding.Intent.FindingId, run.HeadSha,
                FindingDecisionState.Approved, null, binding.DecisionActor, run.StartedAt, binding.DecisionVersion, binding.DecisionOrigin);
            var payload = FindingEligibility.ReadPayload(run.Findings.SingleOrDefault(f => f.DedupeKey == binding.Intent.DedupeKey)?.FindingJson);
            var anchor = payload is { Anchor: { } a, AnchorDowngraded: false } ? new ThreadAnchor(a.FilePath, a.StartLine, a.EndLine) : null;
            if (binding.Intent.HeadSha != run.HeadSha || binding.Intent.WriterId != user.Id || binding.Intent.Target.NewAnchor != anchor
                || !FindingEligibility.CanPublish(run with { Success = true }, binding.Intent.FindingId, decision))
                throw new ArgumentException("Source finding does not bind validated payload and decision.");
        }
        if (Progress.Deliveries is null || !Progress.Deliveries.Select(d => d.Id).SequenceEqual(Snapshot.Writes.Select(w => w.Id))
            || Snapshot.Writes.Where((w, i) =>
            {
                var d = Progress.Deliveries[i];
                return w.Body is null && (d.ReplyAttempted || d.ReplyDelivered || d.ReplySuperseded)
                    || w.Status is null && (d.StatusAttempted || d.StatusSettled || d.StatusSuperseded);
            }).Any()
            || Progress.Deliveries.Any(d => d.ReplyDelivered && !d.ReplyAttempted
                || d.ReplySuperseded && (d.ReplyAttempted || d.ReplyDelivered) || d.StatusSuperseded && !d.StatusSettled)
            || Progress.SummaryThreadId is <= 0 || Progress.SummaryThreadId is not null && !Progress.SummaryAttempted
            || Progress.SummaryBody is not null && string.IsNullOrWhiteSpace(Progress.SummaryBody)
            || Progress.SummaryAttempted && Progress.SummaryBody is null
            || run.Pipeline == nameof(RunKind.ReviewDraft) && (Snapshot.Writes.Length != 0 || Snapshot.Findings.Length != 0
                || Progress.SummaryBody is not null || Progress.SummaryAttempted || Progress.SummaryThreadId is not null)
            || Progress.SourceCompleted && (!Progress.SourceReviewPersisted || !DeliveriesComplete))
            throw new ArgumentException("Malformed source delivery progress.");
    }

    public SourcePublicationEnvelope Advance(long expectedRevision, SourcePublicationProgress next)
    {
        Validate();
        if (Revision != expectedRevision) throw new InvalidOperationException("Source publication revision conflict.");
        if (next is null || Progress.SourceReviewPersisted && !next.SourceReviewPersisted
            || Progress.SourceCompleted && !next.SourceCompleted || Progress.SourceSuperseded && !next.SourceSuperseded
            || Progress.SummaryAttempted && !next.SummaryAttempted
            || Progress.SummaryBody is not null && next.SummaryBody != Progress.SummaryBody
            || Progress.SummaryThreadId is not null && next.SummaryThreadId != Progress.SummaryThreadId
            || next.Deliveries is null || next.Deliveries.Length != Progress.Deliveries.Length
            || Progress.Deliveries.Where((d, i) =>
            {
                var n = next.Deliveries[i];
                return d.Id != n.Id || d.ReplyAttempted && !n.ReplyAttempted || d.ReplyDelivered && !n.ReplyDelivered
                    || d.ReplySuperseded && !n.ReplySuperseded || d.StatusAttempted && !n.StatusAttempted
                    || d.StatusSettled && (n.StatusSettled != d.StatusSettled || n.StatusSuperseded != d.StatusSuperseded);
            }).Any())
            throw new InvalidOperationException("Source publication evidence cannot be replaced.");
        var advanced = this with { Revision = checked(Revision + 1), Progress = next };
        advanced.Validate();
        return advanced.Copy();
    }
}

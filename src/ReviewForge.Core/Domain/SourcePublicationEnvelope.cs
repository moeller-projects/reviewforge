using System.Text.Json;
using System.Text.Json.Serialization;

namespace ReviewForge.Core.Domain;

/// <summary>Original review inputs only. Finding attempts and receipts remain on the finding rows.</summary>
public sealed record SourcePublicationSnapshot(ReviewRun Run, PullRequest PullRequest, CurrentUser User,
    ReviewNarrative Narrative, ReviewUncertainty[] Uncertainties, int[] RequiredCriteriaIds,
    FixSourceWrite[] Writes, SourceFindingBinding[] Findings, SourcePublicationRequest? Request = null,
    int[]? UnansweredThreadIds = null, string? RuleBookVersion = null, string? ReviewDepth = null,
    ChangedFile[]? ChangedFileManifest = null, SourceFixInputs? FixInputs = null);

/// <summary>Frozen proposal inputs only; automatic work is selected after current approval and allocation.</summary>
public sealed record SourceFixInputs(FixContinuationPolicy Policy, System.Collections.Immutable.ImmutableArray<SelectedFixWork> Candidates);

/// <summary>Original trusted queue scope, without tracing context or configuration.</summary>
public sealed record SourcePublicationRequest(RunKind Kind, string Trigger, bool ForceReview, int? FixThreadId,
    DateTimeOffset EnqueuedAt, string? RequestedHeadSha, SourceCommandScope[] Commands, string[] ChangedFiles,
    bool? AutomaticFixesEnabled = null, ReviewerVote? CleanVote = null, bool IncludeSuggestedFix = true);

/// <summary>Original creator command facts, not a finding approval or an automatic fix selection.</summary>
public sealed record SourceCommandScope(FixCommand Command, string AuthorId, DateTimeOffset PublishedAt);

public sealed record SourceFindingBinding(FindingPublicationIntent Intent, long DecisionVersion,
    DecisionOrigin DecisionOrigin, string DecisionActor);

public sealed record SourcePublicationProgress(bool DraftReady, bool SourceReviewPersisted, bool SourceCompleted,
    FixSourceDelivery[] Deliveries, string? SummaryBody = null, bool SummaryAttempted = false, int? SummaryThreadId = null,
    bool SourceSuperseded = false, SourceFindingBinding[]? Allocations = null, bool SummaryNotAttempted = false,
    long SummaryAttemptRevision = 0);

/// <summary>Run-owned source authority, independent of fix selection. Not activated for legacy PR08 checkpoints.</summary>
public sealed record SourcePublicationEnvelope(int Format, long Revision, SourcePublicationSnapshot Snapshot,
    SourcePublicationProgress Progress)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public Guid RunId => Snapshot.Run.Id;
    [JsonIgnore] public bool PlanFrozen => Format == 1 || Progress.Allocations is not null;
    [JsonIgnore] public SourceFindingBinding[] FindingBindings => Format == 1 ? Snapshot.Findings : Progress.Allocations ?? [];
    public bool IsComplete => PlanFrozen && Progress.SourceCompleted && Progress.SourceReviewPersisted && DeliveriesComplete;
    private bool DeliveriesComplete => (Snapshot.Run.Pipeline == nameof(RunKind.ReviewDraft)
        || Progress.SummaryThreadId is not null || Progress.SourceSuperseded && (!Progress.SummaryAttempted || Progress.SummaryNotAttempted)) && Snapshot.Writes.All(w =>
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

    /// <summary>Persist original DATA before any policy append. Null allocations mean not yet planned, not empty output.</summary>
    public static SourcePublicationEnvelope Bootstrap(SourcePublicationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var envelope = new SourcePublicationEnvelope(2, 0, snapshot, new(true, false, false,
            snapshot.Writes.Select(w => new FixSourceDelivery(w.Id)).ToArray()));
        envelope.Validate();
        return envelope.Copy();
    }

    public SourcePublicationEnvelope Initial() => Format switch
    {
        1 => Create(Snapshot), 2 => Bootstrap(Snapshot),
        _ => throw new ArgumentException("Unknown source publication format."),
    };

    // Serialization is also the store boundary: no caller-owned arrays, dictionaries or mutable RichFinding instances escape.
    public SourcePublicationEnvelope Copy() => JsonSerializer.Deserialize<SourcePublicationEnvelope>(
        JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
    public bool SameSnapshot(SourcePublicationEnvelope other) => Format == other.Format &&
        JsonSerializer.Serialize(Snapshot, JsonOptions) == JsonSerializer.Serialize(other.Snapshot, JsonOptions);

    public void ValidateFindingIntent(FindingPublicationIntent intent)
    {
        if (FindingBindings.SingleOrDefault(b => b.Intent.DedupeKey == intent.DedupeKey) is { } binding && binding.Intent != intent)
            throw new InvalidOperationException("Finding operation conflicts with the frozen source allocation.");
    }

    public void ValidateStoredRun(ReviewRun run)
    {
        Validate();
        static string? Payload(string? json) => FindingEligibility.ReadPayload(json) is { } payload
            ? JsonSerializer.Serialize(payload with { Comparison = null }, JsonOptions) : json;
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
        if (Format is not (1 or 2) || Revision < 0 || Snapshot is not { Run: { } run, PullRequest: { } pr, User: { } user }
            || run.Id == Guid.Empty || run.Pr is null || string.IsNullOrWhiteSpace(run.Pr.Org)
            || string.IsNullOrWhiteSpace(run.Pr.Project) || string.IsNullOrWhiteSpace(run.Pr.RepositoryId) || run.Pr.PrId <= 0
            || string.IsNullOrWhiteSpace(run.HeadSha) || !Enum.IsDefined(run.Kind) || run.StartedAt == default || run.CompletedAt is not null || run.Success
            || run.Diagnostics is not null || run.Findings is null || run.FindingObservations is null
            || run.Pipeline is not (nameof(RunKind.Review) or nameof(RunKind.ReviewDraft))
            || pr.Id != run.Pr.PrId || pr.SourceCommitSha != run.HeadSha || pr.IsDraft || string.IsNullOrWhiteSpace(pr.CreatorId)
            || !Uri.TryCreate(pr.CloneUrl, UriKind.Absolute, out var clone) || clone.UserInfo.Length != 0 || clone.Query.Length != 0 || clone.Fragment.Length != 0
            || string.IsNullOrWhiteSpace(user.Id) || Snapshot.Narrative is null || Snapshot.Uncertainties is null
            || Snapshot.RequiredCriteriaIds is null || Snapshot.RequiredCriteriaIds.Any(id => id <= 0)
            || Snapshot.UnansweredThreadIds?.Any(id => id <= 0) == true
            || Snapshot.Writes is null || Snapshot.Findings is null || Progress is null || !Progress.DraftReady)
            throw new ArgumentException("Malformed source publication snapshot or version.");
        if (run.Findings.Select(f => f.DedupeKey).Distinct(StringComparer.Ordinal).Count() != run.Findings.Count
            || run.FindingObservations.Select(o => o.Id).Distinct().Count() != run.FindingObservations.Count
            || run.Findings.Any(f => string.IsNullOrWhiteSpace(f.DedupeKey))
            || run.FindingObservations.Any(o => o.Id == Guid.Empty || !Enum.IsDefined(o.Origin)
                || !Enum.IsDefined(o.Validation) || !Enum.IsDefined(o.Verification))
            || FindingBindings.Select(f => f.Intent.FindingId).Distinct(StringComparer.Ordinal).Count() != FindingBindings.Length
            || FindingBindings.Select(f => f.Intent.DedupeKey).Distinct(StringComparer.Ordinal).Count() != FindingBindings.Length)
            throw new ArgumentException("Duplicate source publication identity.");
        if (Format == 1 && (Snapshot.Request is not null || Progress.Allocations is not null)
            || Format == 2 && (Snapshot.Findings.Length != 0 || Snapshot.Request is not { } request
                || request.Kind.ToString() != run.Pipeline || request.EnqueuedAt == default
                || request.Trigger is not ("Manual" or "Discovery" or "ResolveCommand" or "FixCommand")
                || request.CleanVote is not (null or ReviewerVote.NoResponse or ReviewerVote.Approved or ReviewerVote.ApprovedWithSuggestions)
                || request.FixThreadId is <= 0 || request.Trigger == "FixCommand" && request.FixThreadId is null
                || request.RequestedHeadSha is not null && request.RequestedHeadSha != run.HeadSha
                || request.Commands is null || request.ChangedFiles is null
                || request.ChangedFiles.Any(string.IsNullOrWhiteSpace)
                || request.ChangedFiles.Distinct(StringComparer.Ordinal).Count() != request.ChangedFiles.Length
                || request.Commands.Any(c => c is null || c.Command is null)
                || request.Commands.Select(c => c.Command.ThreadId).Distinct().Count() != request.Commands.Length
                || request.Commands.Any(c => !string.Equals(c.AuthorId, pr.CreatorId, StringComparison.OrdinalIgnoreCase)
                    || c.PublishedAt == default || c.Command.ThreadId <= 0
                    || !FixContinuationSelection.ValidAnchor(c.Command.Anchor)
                    || c.Command.Instruction?.Length > ResolveCommandDetector.MaxFixInstructionChars
                    || c.Command.QuotedComment is null || c.Command.QuotedComment.Length > ResolveCommandDetector.MaxFixQuotedCommentChars + 1)))
            throw new ArgumentException("Malformed source bootstrap scope or allocation authority.");
        if (Snapshot.ChangedFileManifest is { } manifest && (manifest.Any(f => f is null || string.IsNullOrWhiteSpace(f.Path)
            || !Enum.IsDefined(f.ChangeType)) || Snapshot.Request is { } scope && !manifest.Select(f => f.Path).SequenceEqual(scope.ChangedFiles)))
            throw new ArgumentException("Source changed-file manifest conflicts with original request scope.");
        if (Snapshot.FixInputs is { } inputs)
        {
            if (Format != 2 || Snapshot.Request?.AutomaticFixesEnabled != true)
                throw new ArgumentException("Fix inputs require an enabled source policy.");
            new FixContinuationSelection(run.Id, run.HeadSha, inputs.Policy, inputs.Candidates)
                { Pr = run.Pr, SourcePublicationRunId = run.Id }.Validate();
        }
        SourcePublicationValidation.Validate(Snapshot.Writes, FindingBindings.ToDictionary(f => f.Intent.DedupeKey, f => f.Intent.Target));
        static bool ValidComment(FixSourceComment c) => !string.IsNullOrWhiteSpace(c.AuthorId) && Enum.IsDefined(c.Origin)
            && c.PublishedAt != default && c.BodyHash is { Length: 64 } && c.BodyHash.All(Uri.IsHexDigit);
        if (Snapshot.Writes.Any(w => !ValidComment(w.Root) || w.ExpectedHuman is { } human && !ValidComment(human)
            || w.Anchor is not null && !FixContinuationSelection.ValidAnchor(w.Anchor)))
            throw new ArgumentException("Malformed source target fingerprint or anchor.");
        foreach (var binding in FindingBindings)
        {
            binding.Intent.Validate();
            var decision = FindingDecision.Restore(run.Id, binding.Intent.FindingId, run.HeadSha,
                FindingDecisionState.Approved, null, binding.DecisionActor, run.StartedAt, binding.DecisionVersion, binding.DecisionOrigin);
            var payload = FindingEligibility.ReadPayload(run.Findings.SingleOrDefault(f => f.DedupeKey == binding.Intent.DedupeKey)?.FindingJson);
            var anchor = payload is { Anchor: { } a, AnchorDowngraded: false } ? new ThreadAnchor(a.FilePath, a.StartLine, a.EndLine) : null;
            if (binding.Intent.HeadSha != run.HeadSha || binding.Intent.WriterId != user.Id || binding.Intent.Target.NewAnchor != anchor
                || run.FindingObservations.SingleOrDefault(o => o.Id.ToString("N") == binding.Intent.FindingId)?.DedupeKey != binding.Intent.DedupeKey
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
                || d.ReplySuperseded && (d.ReplyAttempted && !d.ReplyNotAttempted || d.ReplyDelivered)
                || d.ReplyNotAttempted && (Format != 2 || !d.ReplyAttempted || d.ReplyDelivered)
                || d.ReplyAttemptRevision < 0 || d.ReplyAttemptRevision > Revision
                || d.ReplyAttemptRevision > 0 && (Format != 2 || !d.ReplyAttempted)
                || d.StatusSuperseded && !d.StatusSettled)
            || Progress.SummaryThreadId is <= 0 || Progress.SummaryThreadId is not null && !Progress.SummaryAttempted
            || Progress.SummaryBody is not null && string.IsNullOrWhiteSpace(Progress.SummaryBody)
            || Progress.SummaryAttempted && Progress.SummaryBody is null
            || Progress.SummaryNotAttempted && (Format != 2 || !Progress.SummaryAttempted || Progress.SummaryThreadId is not null)
            || Progress.SummaryAttemptRevision < 0 || Progress.SummaryAttemptRevision > Revision
            || Progress.SummaryAttemptRevision > 0 && (Format != 2 || !Progress.SummaryAttempted)
            || run.Pipeline == nameof(RunKind.ReviewDraft) && (Snapshot.Writes.Length != 0 || FindingBindings.Length != 0
                || Progress.SummaryBody is not null || Progress.SummaryAttempted || Progress.SummaryThreadId is not null)
            || !PlanFrozen && (Progress.SourceReviewPersisted || Progress.SourceCompleted || Progress.SummaryBody is not null
                || Progress.SummaryAttempted || Progress.SummaryThreadId is not null
                || Progress.Deliveries.Any(d => d.ReplyAttempted || d.ReplyDelivered || d.ReplySuperseded || d.StatusAttempted || d.StatusSettled))
            || Progress.SourceCompleted && (!PlanFrozen || !Progress.SourceReviewPersisted || !DeliveriesComplete))
            throw new ArgumentException("Malformed source delivery progress.");
    }

    // A positive no-call proof belongs to one reservation, never to a future retry or a legacy unknown attempt.
    private bool ValidAttemptTransition(long stamp, bool attempted, bool noCall, bool terminal,
        long nextStamp, bool nextAttempted, bool nextNoCall, bool nextTerminal)
    {
        if (nextStamp != stamp)
            return Format == 2 && !terminal && (!attempted || noCall && stamp > 0)
                && nextStamp == checked(Revision + 1) && nextAttempted && !nextNoCall && !nextTerminal;
        return !(noCall && !nextNoCall) && !(nextNoCall && !noCall && (stamp == 0 || !attempted));
    }

    public SourcePublicationEnvelope Advance(long expectedRevision, SourcePublicationProgress next)
    {
        Validate();
        if (Revision != expectedRevision) throw new InvalidOperationException("Source publication revision conflict.");
        if (next is null || Progress.Allocations is not null && JsonSerializer.Serialize(Progress.Allocations, JsonOptions)
                != JsonSerializer.Serialize(next.Allocations, JsonOptions)
            || Progress.SourceReviewPersisted && !next.SourceReviewPersisted
            || Progress.SourceCompleted && !next.SourceCompleted || Progress.SourceSuperseded && !next.SourceSuperseded
            || Progress.SummaryAttempted && !next.SummaryAttempted
            || !ValidAttemptTransition(Progress.SummaryAttemptRevision, Progress.SummaryAttempted, Progress.SummaryNotAttempted,
                Progress.SummaryThreadId is not null || Progress.SourceSuperseded, next.SummaryAttemptRevision,
                next.SummaryAttempted, next.SummaryNotAttempted, next.SummaryThreadId is not null || next.SourceSuperseded)
            || Progress.SummaryBody is not null && next.SummaryBody != Progress.SummaryBody
            || Progress.SummaryThreadId is not null && next.SummaryThreadId != Progress.SummaryThreadId
            || next.Deliveries is null || next.Deliveries.Length != Progress.Deliveries.Length
            || Progress.Deliveries.Where((d, i) =>
            {
                var n = next.Deliveries[i];
                return d.Id != n.Id || d.ReplyAttempted && !n.ReplyAttempted || d.ReplyDelivered && !n.ReplyDelivered
                    || d.ReplySuperseded && !n.ReplySuperseded
                    || !ValidAttemptTransition(d.ReplyAttemptRevision, d.ReplyAttempted, d.ReplyNotAttempted,
                        d.ReplyDelivered || d.ReplySuperseded, n.ReplyAttemptRevision, n.ReplyAttempted,
                        n.ReplyNotAttempted, n.ReplyDelivered || n.ReplySuperseded) || d.StatusAttempted && !n.StatusAttempted
                    || d.StatusSettled && (n.StatusSettled != d.StatusSettled || n.StatusSuperseded != d.StatusSuperseded);
            }).Any())
            throw new InvalidOperationException("Source publication evidence cannot be replaced.");
        if (!PlanFrozen && next.Allocations is not null
            && JsonSerializer.Serialize(Progress with { Allocations = next.Allocations }, JsonOptions) != JsonSerializer.Serialize(next, JsonOptions))
            throw new InvalidOperationException("Freeze allocations before advancing source output.");
        var advanced = this with { Revision = checked(Revision + 1), Progress = next };
        advanced.Validate();
        return advanced.Copy();
    }
}

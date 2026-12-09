using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace ReviewForge.Core.Domain;

/// <summary>Selected AutoFix settings, not live configuration. Ordinary resolve does not use this checkpoint.</summary>
public sealed record FixContinuationPolicy(AutoFixPublishMode PublishMode,
    AutoFixCommitGranularity CommitGranularity, string? CommitAuthorName, string? CommitAuthorEmail,
    int FixPassMaxIterations)
{
    /// <summary>Accepted fixes, not attempts or candidates. Legacy selections could apply all their (at most 50) items.</summary>
    public int MaxAppliedFixes { get; init; } = 50;
}

/// <summary>Exactly one validated deterministic proposal or one exact author command, never a PR-wide scope.</summary>
public sealed record SelectedFixWork(string Key, FixOrigin Origin, FixProposal? Proposal,
    FixCommand? Command, DateTimeOffset? SourceCommentAt)
{
    public bool RequiresPlainDelivery { get; init; }
    public FixSourceTargetIntent? SourceTarget { get; init; }
}

/// <summary>Source publication context is separate from the current proposal's editing range.</summary>
public sealed record FixSourceTargetIntent(ThreadAnchor? NewAnchor, string NewBody, int? ExistingThreadId,
    ThreadAnchor? ExistingAnchor, string? ExistingBody, string UpdateBody)
{
    public bool Matches(ReviewThread thread, string key, CurrentUser user)
        => thread.DedupeKey == key && thread.Comments.Count > 0
            && thread.Comments[0].IsBot && thread.Comments[0].AuthorId == user.Id
            && (ExistingThreadId is null
                ? thread.Anchor == NewAnchor && thread.Comments[0].Text == NewBody
                : thread.Id == ExistingThreadId && thread.Anchor == ExistingAnchor && thread.Comments[0].Text == ExistingBody);
}

/// <summary>Frozen source-review publication inputs, never agent messages or editable context.</summary>
public sealed record FixSourceReview(ReviewRun Run, PullRequest PullRequest, CurrentUser User,
    ReviewNarrative Narrative, ReviewUncertainty[] Uncertainties, RichFinding[] Findings, string SummaryBody)
{
    public bool IncludeSuggestedFix { get; init; } = true;
    public int[] RequiredCriteriaIds { get; init; } = [];
    public FixSourceReply[] CommandReplies { get; init; } = [];
    public int[] UnansweredThreadIds { get; init; } = [];
    public TriageOperation[] ThreadOperations { get; init; } = [];
    public FixSourceWrite[] Writes { get; init; } = [];
    public Dictionary<string, FixSourceTargetIntent> FindingTargets { get; init; } = new(StringComparer.Ordinal);
}

/// <summary>Frozen source reply/status target and human revision, independent of bounded fix output.</summary>
public sealed record FixSourceWrite(string Id, int ThreadId, string? DedupeKey, ThreadAnchor? Anchor,
    FixSourceComment Root, FixSourceComment? ExpectedHuman, string? Body, ReviewThreadStatus? Status);
public sealed record FixSourceComment(string AuthorId, ThreadCommentOrigin Origin, string BodyHash, DateTimeOffset PublishedAt)
{
    public static FixSourceComment? From(ThreadComment? comment) => comment is null ? null
        : new(comment.AuthorId, comment.Origin, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(comment.Text))), comment.PublishedAt);
}
public sealed record FixSourceDelivery(string Id, bool ReplyAttempted = false, bool ReplyDelivered = false,
    bool ReplySuperseded = false, bool StatusAttempted = false, bool StatusSettled = false, bool StatusSuperseded = false,
    bool ReplyNotAttempted = false, long ReplyAttemptRevision = 0);
public sealed record FixSourceReply(int ThreadId, string Text);

public sealed record FixPlainDelivery(string Body, int ThreadId, DateTimeOffset SourceCommentAt,
    bool Attempted = false, bool Delivered = false);

/// <summary>Operational work selected before finding publication; contains no model conversation or prompts.</summary>
public sealed record FixContinuationSelection(Guid RunId, string HeadSha, FixContinuationPolicy Policy,
    ImmutableArray<SelectedFixWork> Items)
{
    /// <summary>Required by the checkpoint execution boundary; absent only on pre-consumer records.</summary>
    public PrKey? Pr { get; init; }
    public FixSourceReview? SourceReview { get; init; }
    public Guid? SourcePublicationRunId { get; init; }

    public void ValidateSourceReference(SourcePublicationEnvelope? source)
    {
        if (SourcePublicationRunId is null) return;
        if (source is null || source.RunId != RunId || source.Snapshot.Run.Pr != Pr
            || source.Snapshot.Run.HeadSha != HeadSha || !source.PlanFrozen || source.Snapshot.FixInputs is not { } inputs
            || inputs.Policy != Policy)
            throw new InvalidOperationException("Missing or conflicting run-owned fix source.");
        foreach (var item in Items)
        {
            var candidate = inputs.Candidates.SingleOrDefault(c => c.Key == item.Key);
            if (candidate is null || System.Text.Json.JsonSerializer.Serialize(candidate with { SourceTarget = null })
                != System.Text.Json.JsonSerializer.Serialize(item with { SourceTarget = null })
                || item.Proposal is not null && source.FindingBindings.SingleOrDefault(b => b.Intent.DedupeKey == item.Key)?.Intent.Target != item.SourceTarget)
                throw new InvalidOperationException("Fix work is not bound to its frozen source inputs and allocation.");
        }
    }

    public void Validate()
    {
        if (RunId == Guid.Empty || string.IsNullOrWhiteSpace(HeadSha) || Policy is null
            || !Enum.IsDefined(Policy.PublishMode) || !Enum.IsDefined(Policy.CommitGranularity)
            || Policy.FixPassMaxIterations is < 2 or > 30
            || (Policy.PublishMode == AutoFixPublishMode.CommitOnHead
                && (string.IsNullOrWhiteSpace(Policy.CommitAuthorName) || string.IsNullOrWhiteSpace(Policy.CommitAuthorEmail)))
            || Policy.MaxAppliedFixes is < 1 or > 50 || Items.IsDefaultOrEmpty)
            throw new ArgumentException("Malformed fix continuation selection.");
        if (SourcePublicationRunId is { } sourceId && (sourceId != RunId || Pr is null || SourceReview is not null))
            throw new ArgumentException("Conflicting source publication reference.");
        if (SourceReview is { } source && (Pr is null || source.Run.Id != RunId || source.Run.Pr != Pr
            || source.Run.HeadSha != HeadSha || source.Run.CompletedAt is not null || source.Run.Success
            || source.PullRequest.SourceCommitSha != HeadSha || string.IsNullOrWhiteSpace(source.PullRequest.CreatorId)
            || source.PullRequest.Id != Pr.PrId || source.PullRequest.IsDraft || source.User is null || string.IsNullOrWhiteSpace(source.User.Id)
            || source.Findings is null || source.Narrative is null || source.Uncertainties is null || source.RequiredCriteriaIds is null
            || string.IsNullOrWhiteSpace(source.SummaryBody)))
            throw new ArgumentException("Malformed source-review publication context.");
        if (SourceReview is { } frozen) SourcePublicationValidation.Validate(frozen.Writes, frozen.FindingTargets);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Key) || !keys.Add(item.Key) || !Enum.IsDefined(item.Origin)
                || (item.RequiresPlainDelivery && item.Command is null)
                || ((SourceReview is not null || SourcePublicationRunId is not null) && item.Command is not null && !item.RequiresPlainDelivery))
                throw new ArgumentException("Malformed selected fix identity.");
            if (item.SourceTarget is { } target && (SourceReview is null && SourcePublicationRunId is null || item.Proposal is null
                || target.NewAnchor is null || !ValidAnchor(target.NewAnchor) || !RepoPath.PathComparer.Equals(RepoPath.Normalize(target.NewAnchor.FilePath), RepoPath.Normalize(item.Proposal.FilePath))
                || string.IsNullOrWhiteSpace(target.NewBody) || string.IsNullOrWhiteSpace(target.UpdateBody) || target.ExistingThreadId is <= 0
                || (target.ExistingThreadId is null && (target.ExistingAnchor is not null || target.ExistingBody is not null))
                || (target.ExistingThreadId is not null && string.IsNullOrWhiteSpace(target.ExistingBody))
                || (target.ExistingAnchor is not null && (!ValidAnchor(target.ExistingAnchor)
                    || !RepoPath.PathComparer.Equals(RepoPath.Normalize(target.ExistingAnchor.FilePath), RepoPath.Normalize(item.Proposal.FilePath))))))
                throw new ArgumentException("Malformed source-target publication intent.");
            if (item.Origin == FixOrigin.Deterministic)
            {
                var proposal = item.Proposal;
                if (proposal is null || item.Command is not null || item.SourceCommentAt is not null
                    || proposal.Origin != FixOrigin.Deterministic || proposal.SourceThreadId is not null
                    || !ValidAnchor(new(proposal.FilePath, proposal.StartLine, proposal.EndLine))
                    || proposal.Replacement is null || proposal.Rationale is null)
                    throw new ArgumentException("Malformed selected deterministic proposal.");
            }
            else
            {
                var command = item.Command;
                if (item.Proposal is not null || command is null || command.ThreadId <= 0
                    || item.SourceCommentAt is null || !ValidAnchor(command.Anchor)
                    || command.Instruction?.Length > ResolveCommandDetector.MaxFixInstructionChars
                    || command.QuotedComment is null || command.QuotedComment.Length > ResolveCommandDetector.MaxFixQuotedCommentChars + 1)
                    throw new ArgumentException("Malformed selected author command.");
            }
        }
    }

    internal static bool ValidAnchor(ThreadAnchor? anchor) => anchor is not null
        && !string.IsNullOrWhiteSpace(anchor.FilePath) && anchor.StartLine > 0 && anchor.EndLine >= anchor.StartLine;
}

public enum FixContinuationStatus { Selected, PublicationReady, PushPending, Pushed, Completed, Skipped, Failed, PushRejected, PushNotAttempted, CommitPreparing, BudgetDeferred }

/// <summary>Definitive pin/CAS rejection evidence and its recoverable reply, not an ambiguous transport exception.</summary>
public sealed record FixPushRejection(string ExpectedHeadSha, string ActualHeadSha, string ReplyBody);

/// <summary>Pre-push abandonment: canonical intent absent and no item entered PushPending.</summary>
public sealed record FixPushNotAttempted(string ReplyBody);

/// <summary>Rendered, recoverable publication data. Thread allocation/binding is stored in progress.</summary>
public sealed record FixPublicationIntent(string Body, ThreadAnchor Anchor, string TargetKey);

public sealed record FixContinuationProgress(FixContinuationStatus Status, int? ThreadId,
    FixPublicationIntent? Publication, string? CommitSha, string? Outcome)
{
    public FixPlainDelivery? PlainDelivery { get; init; }
    public ImmutableArray<FixSourceDelivery> SourceDeliveries { get; init; } = [];
    public bool SourceSuperseded { get; init; }
    public bool SourceReviewPersisted { get; init; }
    public bool SourceSummaryAttempted { get; init; }
    public int? SourceSummaryThreadId { get; init; }
    public FixPushRejection? Rejection { get; init; }
    public FixPushNotAttempted? NotAttempted { get; init; }
    public bool IsTerminal => Status is FixContinuationStatus.Completed or FixContinuationStatus.Skipped or FixContinuationStatus.Failed;
}

/// <summary>Immutable selection plus revision-fenced monotonic operational progress, independent of execution completion.</summary>
public sealed record FixContinuation(FixContinuationSelection Selection, long Revision,
    ImmutableArray<FixContinuationProgress> Progress)
{
    public bool SourceDeliveriesComplete => Selection.SourceReview is not { } source
        || (!Progress.IsDefaultOrEmpty
            && source.ThreadOperations.Count(op => op.Op != TriageOp.None) + source.CommandReplies.Length == source.Writes.Length
            && source.Writes.All(write => Progress[0].SourceDeliveries.Any(d => d.Id == write.Id
            && (write.Body is null || d.ReplyDelivered || d.ReplySuperseded) && (write.Status is null || d.StatusSettled)))
            && (!Progress[0].SourceSummaryAttempted || Progress[0].SourceSummaryThreadId is not null));

    public bool IsComplete => !Progress.IsDefaultOrEmpty && SourceDeliveriesComplete
        && (Selection.SourceReview is null || Progress[0].SourceReviewPersisted) && Progress.Select((p, i) => p.IsTerminal
        && (!Selection.Items[i].RequiresPlainDelivery || p.Status == FixContinuationStatus.Completed
            || p.PlainDelivery is { Delivered: true })).All(fulfilled => fulfilled);

    public static FixContinuation Create(FixContinuationSelection selection)
    {
        selection.Validate();
        return new(selection, 0, selection.Items.Select((_, index) => new FixContinuationProgress(
            FixContinuationStatus.Selected, null, null, null, null)
            { SourceDeliveries = index == 0 && selection.SourceReview is { } source
                ? source.Writes.Select(w => new FixSourceDelivery(w.Id)).ToImmutableArray() : [] }).ToImmutableArray());
    }

    public void Validate()
    {
        Selection.Validate();
        if (Revision < 0 || Progress.IsDefault || Progress.Length != Selection.Items.Length)
            throw new ArgumentException("Malformed fix continuation progress.");
        for (var i = 0; i < Progress.Length; i++) ValidateProgress(i, Progress[i]);
        if (Progress[0].SourceSuperseded && Progress.Any(p => p.Publication is not null || p.CommitSha is not null
            || p.Status is not (FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred
                or FixContinuationStatus.Skipped or FixContinuationStatus.Failed)))
            throw new ArgumentException("Superseded source cannot contain started fix output.");
        if (Progress.Count(p => p.Publication is not null || p.Status == FixContinuationStatus.CommitPreparing)
            > Selection.Policy.MaxAppliedFixes)
            throw new ArgumentException("Accepted fixes exceed the frozen applied budget.");
        if (Progress.Any(p => p.NotAttempted is not null) && Progress.Any(p => p.Status is
            FixContinuationStatus.PushPending or FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected
            || p.Rejection is not null || (p.Status == FixContinuationStatus.Completed && p.NotAttempted is null
                && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead)))
            throw new ArgumentException("No-attempt evidence cannot coexist with a crossed push boundary.");
    }

    public FixContinuation Advance(long expectedRevision, string key, FixContinuationProgress next)
    {
        Validate();
        var index = -1;
        for (var i = 0; i < Selection.Items.Length; i++)
            if (Selection.Items[i].Key == key) { index = i; break; }
        if (Revision != expectedRevision || index < 0)
            throw new InvalidOperationException("Fix continuation revision or item conflict.");
        var previous = Progress[index];
        if (next is null) throw new ArgumentException("Missing fix continuation progress.");
        var auxiliaryOnly = next with { PlainDelivery = previous.PlainDelivery,
            SourceSummaryAttempted = previous.SourceSummaryAttempted, SourceSummaryThreadId = previous.SourceSummaryThreadId,
            SourceSuperseded = previous.SourceSuperseded, SourceReviewPersisted = previous.SourceReviewPersisted,
            SourceDeliveries = previous.SourceDeliveries } == previous;
        if (previous.SourceDeliveries.Length != next.SourceDeliveries.Length
            || previous.SourceDeliveries.Where((delivery, i) =>
            {
                var updated = next.SourceDeliveries[i];
                return delivery.Id != updated.Id || (delivery.ReplyAttempted && !updated.ReplyAttempted)
                    || (delivery.ReplyDelivered && !updated.ReplyDelivered)
                    || (delivery.ReplySuperseded && !updated.ReplySuperseded)
                    || (delivery.StatusAttempted && !updated.StatusAttempted)
                    || (delivery.StatusSettled && updated != delivery with { ReplyAttempted = updated.ReplyAttempted, ReplyDelivered = updated.ReplyDelivered, ReplySuperseded = updated.ReplySuperseded });
            }).Any())
            throw new InvalidOperationException("Source delivery evidence cannot be replaced.");
        if ((!CanAdvance(previous.Status, next.Status) && !auxiliaryOnly)
            || (previous.Status == FixContinuationStatus.BudgetDeferred
                && ((next.Status == FixContinuationStatus.Skipped && next.Outcome != previous.Outcome)
                    || (next.Status == FixContinuationStatus.Selected && next.Outcome is not null)))
            || (previous.PlainDelivery is { } delivery && (next.PlainDelivery is null
                || next.PlainDelivery.Body != delivery.Body || next.PlainDelivery.ThreadId != delivery.ThreadId
                || next.PlainDelivery.SourceCommentAt != delivery.SourceCommentAt
                || (delivery.Attempted && !next.PlainDelivery.Attempted) || (delivery.Delivered && !next.PlainDelivery.Delivered)))
            || (previous.SourceSuperseded && !next.SourceSuperseded)
            || (previous.SourceReviewPersisted && !next.SourceReviewPersisted)
            || (previous.SourceSummaryAttempted && !next.SourceSummaryAttempted)
            || (previous.SourceSummaryThreadId is not null && next.SourceSummaryThreadId != previous.SourceSummaryThreadId)
            || (previous.ThreadId is not null && next.ThreadId != previous.ThreadId)
            || (previous.Publication is not null && next.Publication != previous.Publication)
            || (previous.CommitSha is not null && next.CommitSha != previous.CommitSha)
            || (previous.NotAttempted is not null && next.NotAttempted != previous.NotAttempted)
            || (previous.NotAttempted is null && next.NotAttempted is not null
                && !(previous.Status is FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.CommitPreparing or FixContinuationStatus.PublicationReady
                    && next.Status == FixContinuationStatus.PushNotAttempted
                    && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead))
            || (previous.Rejection is not null && next.Rejection != previous.Rejection)
            || (previous.Rejection is null && next.Rejection is not null
                && !(previous.Status == FixContinuationStatus.PushPending && next.Status == FixContinuationStatus.PushRejected)))
            throw new InvalidOperationException("Fix continuation cannot replace durable bindings or outcomes.");
        if (next.Status == FixContinuationStatus.Skipped && next.Outcome == "fix budget exhausted"
            && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead
            && Progress.Count(p => p.Publication is not null) < Selection.Policy.MaxAppliedFixes)
            throw new InvalidOperationException("Budget exhaustion requires durable accepted intent.");
        ValidateProgress(index, next);
        var advanced = this with { Revision = checked(Revision + 1), Progress = Progress.SetItem(index, next) };
        advanced.Validate();
        return advanced;
    }

    private bool CanAdvance(FixContinuationStatus previous, FixContinuationStatus next) => previous switch
    {
        FixContinuationStatus.Selected => next is FixContinuationStatus.Selected or FixContinuationStatus.PublicationReady
            or FixContinuationStatus.Skipped or FixContinuationStatus.Failed
            || (next is FixContinuationStatus.CommitPreparing or FixContinuationStatus.PushNotAttempted or FixContinuationStatus.BudgetDeferred
                && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead),
        FixContinuationStatus.BudgetDeferred => next is FixContinuationStatus.BudgetDeferred or FixContinuationStatus.Selected
            or FixContinuationStatus.Skipped or FixContinuationStatus.PushNotAttempted,
        FixContinuationStatus.CommitPreparing => next is FixContinuationStatus.CommitPreparing or FixContinuationStatus.PublicationReady
            or FixContinuationStatus.PushNotAttempted,
        // Persisted intent may already have reached the host; errors cannot discard that obligation.
        FixContinuationStatus.PublicationReady => next == FixContinuationStatus.PublicationReady
            || (next == FixContinuationStatus.PushNotAttempted && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead)
            || (next == FixContinuationStatus.PushPending && Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead)
            || (next == FixContinuationStatus.Completed && Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion),
        FixContinuationStatus.PushPending => next is FixContinuationStatus.PushPending or FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected,
        FixContinuationStatus.Pushed => next is FixContinuationStatus.Pushed or FixContinuationStatus.Completed,
        FixContinuationStatus.PushRejected => next is FixContinuationStatus.PushRejected or FixContinuationStatus.Completed,
        FixContinuationStatus.PushNotAttempted => next is FixContinuationStatus.PushNotAttempted or FixContinuationStatus.Completed,
        _ => false,
    };

    private void ValidateProgress(int index, FixContinuationProgress progress)
    {
        var item = Selection.Items[index];
        if (progress is not null && (progress.SourceDeliveries.IsDefault
            || (index != 0 && !progress.SourceDeliveries.IsEmpty)
            || (index == 0 && !progress.SourceDeliveries.Select(d => d.Id).SequenceEqual(Selection.SourceReview?.Writes.Select(w => w.Id) ?? []))
            || progress.SourceDeliveries.Any(d => d.ReplyNotAttempted || d.ReplyAttemptRevision != 0 || (d.ReplyDelivered && !d.ReplyAttempted)
                || (d.ReplySuperseded && (d.ReplyAttempted || d.ReplyDelivered)) || (d.StatusSuperseded && !d.StatusSettled))))
            throw new ArgumentException("Malformed source delivery evidence.");
        if (progress is not null && (progress.SourceSummaryThreadId is <= 0
            || (progress.SourceSummaryThreadId is not null && !progress.SourceSummaryAttempted)
            || (progress.SourceReviewPersisted && !progress.SourceSuperseded && progress.SourceSummaryThreadId is null)
            || ((progress.SourceSummaryAttempted || progress.SourceSummaryThreadId is not null
                    || progress.SourceSuperseded || progress.SourceReviewPersisted)
                && (index != 0 || Selection.SourceReview is null))))
            throw new ArgumentException("Malformed source-summary publication evidence.");
        if (progress?.PlainDelivery is { } plain && (item.Command is null
            || progress.Status is not (FixContinuationStatus.Skipped or FixContinuationStatus.Failed)
            || plain.ThreadId != item.Command.ThreadId || plain.SourceCommentAt != item.SourceCommentAt
            || string.IsNullOrWhiteSpace(plain.Body) || (plain.Delivered && !plain.Attempted)))
            throw new ArgumentException("Malformed plain-output obligation.");
        if (progress is null || !Enum.IsDefined(progress.Status) || progress.ThreadId is <= 0
            || (item.Command is not null && progress.ThreadId is not null && progress.ThreadId != item.Command.ThreadId)
            || (progress.IsTerminal && string.IsNullOrWhiteSpace(progress.Outcome))
            || (progress.Status is FixContinuationStatus.Selected or FixContinuationStatus.BudgetDeferred or FixContinuationStatus.CommitPreparing or FixContinuationStatus.Skipped or FixContinuationStatus.Failed
                && (progress.Publication is not null || progress.CommitSha is not null))
            || (progress.Status == FixContinuationStatus.BudgetDeferred
                && (Selection.Policy.PublishMode != AutoFixPublishMode.CommitOnHead || progress.ThreadId is null
                    || progress.Rejection is not null || progress.NotAttempted is not null || progress.Outcome != "fix budget exhausted"))
            || (progress.Status == FixContinuationStatus.CommitPreparing
                && (Selection.Policy.PublishMode != AutoFixPublishMode.CommitOnHead || progress.ThreadId is null
                    || progress.Rejection is not null || progress.NotAttempted is not null || progress.Outcome is not null))
            || (progress.Status == FixContinuationStatus.Completed
                && (progress.ThreadId is null || (progress.NotAttempted is null
                    && (progress.Publication is null
                        || (Selection.Policy.PublishMode == AutoFixPublishMode.CommitOnHead && string.IsNullOrWhiteSpace(progress.CommitSha))))))
            || (progress.Status is FixContinuationStatus.PublicationReady or FixContinuationStatus.PushPending or FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected
                && progress.Publication is null)
            || (progress.Status is FixContinuationStatus.PushPending or FixContinuationStatus.Pushed or FixContinuationStatus.PushRejected
                && string.IsNullOrWhiteSpace(progress.CommitSha))
            || (progress.Status == FixContinuationStatus.PushRejected && progress.Rejection is null)
            || (progress.Status == FixContinuationStatus.PushNotAttempted && progress.NotAttempted is null)
            || (progress.NotAttempted is not null && (string.IsNullOrWhiteSpace(progress.NotAttempted.ReplyBody)
                || progress.Status is not (FixContinuationStatus.PushNotAttempted or FixContinuationStatus.Completed)
                || Selection.Policy.PublishMode != AutoFixPublishMode.CommitOnHead || progress.Rejection is not null))
            || (Selection.Policy.PublishMode == AutoFixPublishMode.Suggestion && (progress.CommitSha is not null || progress.Rejection is not null)))
            throw new ArgumentException("Malformed fix continuation outcome.");
        if (progress.Rejection is { } rejection
            && (progress.Status is not (FixContinuationStatus.PushRejected or FixContinuationStatus.Completed)
                || !string.Equals(rejection.ExpectedHeadSha, Selection.HeadSha, StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(rejection.ActualHeadSha)
                || string.IsNullOrWhiteSpace(rejection.ReplyBody)
                || string.Equals(rejection.ExpectedHeadSha, rejection.ActualHeadSha, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Malformed definitive push rejection evidence.");
        if (progress.Publication is { } publication)
        {
            var file = item.Proposal?.FilePath ?? item.Command!.Anchor.FilePath;
            if (string.IsNullOrWhiteSpace(publication.Body) || publication.TargetKey != item.Key
                || !FixContinuationSelection.ValidAnchor(publication.Anchor) || publication.Anchor.FilePath != file)
                throw new ArgumentException("Malformed fix publication intent.");
        }
    }
}

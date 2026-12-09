using System.Collections.Immutable;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Pipeline.Stages;

/// <summary>Owning source execution. Original DATA and frozen fix inputs are atomic with bootstrap.
/// Finding effects use the same publisher as completed REST/MCP publication.</summary>
public sealed class PublishReviewSourceStage(IFindingStore store, IPullRequestSource source,
    FindingPublisher publisher, IFindingDecisionStore decisions, TimeProvider clock) : IReviewStage
{
    public string Name => "publish-review-source";

    public async Task ExecuteAsync(ReviewContext ctx, CancellationToken ct)
    {
        void Guard() => PublishGuardChecks.ThrowIfClaimLost(ctx, "during source publication");
        bool Held() => ctx.PublishGuard?.Invoke() == true;
        var envelope = await store.GetSourcePublicationAsync(ctx.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing source publication authority; no legacy fallback.");
        if (envelope.Format != 2 || envelope.Snapshot.Request is not { Kind: RunKind.Review, AutomaticFixesEnabled: not null })
            throw new InvalidOperationException("Unsupported owning source execution.");
        var snapshot = envelope.Snapshot;
        if (snapshot.Run.Pr != ctx.Pr) throw new InvalidOperationException("Source PR conflicts with execution.");
        ctx.SourcePublication = envelope;
        if (envelope.IsComplete) return;
        Guard();
        SourcePublicationEnvelope? reservation = null;
        async Task Save(SourcePublicationProgress progress, bool reserve = false)
        {
            Guard();
            envelope = await store.AdvanceSourcePublicationAsync(ctx.RunId, envelope.Revision, progress, ct).ConfigureAwait(false);
            ctx.SourcePublication = envelope;
            if (reserve) reservation = envelope;
            Guard();
        }
        async Task<bool> HeadMatches()
        {
            var pr = await source.GetPullRequestAsync(ctx.Pr, ct).ConfigureAwait(false);
            if (pr.Id != ctx.Pr.PrId || string.IsNullOrWhiteSpace(pr.SourceCommitSha))
                throw new InvalidOperationException("Source PR identity/head unavailable.");
            Guard();
            return !pr.IsDraft && string.Equals(pr.SourceCommitSha, snapshot.Run.HeadSha, StringComparison.OrdinalIgnoreCase);
        }
        async Task MutationGuard()
        {
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            if (user.Id != snapshot.User.Id) throw new InvalidOperationException("Source writer changed.");
            if (!await HeadMatches().ConfigureAwait(false)) throw new InvalidOperationException("Source head changed.");
            Guard();
        }

        if (!envelope.PlanFrozen)
        {
            // Append only an initial real policy approval. After disconnect, reread; never blind append.
            var run = (await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false))!;
            foreach (var observation in run.FindingObservations!)
            {
                var id = observation.Id.ToString("N");
                if (!FindingEligibility.CanApprove(run, id, DecisionOrigin.Policy)) continue;
                var latest = await decisions.GetFindingDecisionsAsync(ctx.RunId, ct).ConfigureAwait(false);
                if (latest.Any(d => d.FindingId == id)) continue;
                if (!await HeadMatches().ConfigureAwait(false)) break;
                await MutationGuard().ConfigureAwait(false);
                await decisions.TryAppendFindingDecisionAsync(FindingDecision.PolicyApproval(ctx.RunId, id,
                    snapshot.Run.HeadSha, clock.GetUtcNow()), 0, ct).ConfigureAwait(false);
            }
            envelope = await publisher.PlanSourceAsync(ctx.RunId, Held, snapshot.Request!.IncludeSuggestedFix, ct).ConfigureAwait(false);
            ctx.SourcePublication = envelope;
        }

        if (snapshot.FixInputs is { } inputs)
        {
            var checkpoints = store as IFixContinuationStore ?? throw new InvalidOperationException("Missing fix continuation storage.");
            ctx.FixContinuation = await checkpoints.GetFixContinuationAsync(ctx.RunId, ct).ConfigureAwait(false);
            if (ctx.FixContinuation is null)
            {
                var run = (await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false))!;
                var latest = await decisions.GetFindingDecisionsAsync(ctx.RunId, ct).ConfigureAwait(false);
                var selected = inputs.Candidates.Where(item => item.Command is not null ||
                    envelope.FindingBindings.Any(b => b.Intent.DedupeKey == item.Key
                        && FindingEligibility.CanApprove(run, b.Intent.FindingId, DecisionOrigin.Policy)
                        && FindingEligibility.CanPublish(run with { Success = true }, b.Intent.FindingId,
                            latest.SingleOrDefault(d => d.FindingId == b.Intent.FindingId))))
                    .Select(item => item.Command is not null ? item : item with
                    { SourceTarget = envelope.FindingBindings.Single(b => b.Intent.DedupeKey == item.Key).Intent.Target }).ToImmutableArray();
                if (!selected.IsEmpty)
                {
                    Guard();
                    ctx.FixContinuation = await checkpoints.CreateFixContinuationAsync(new(ctx.RunId,
                        snapshot.Run.HeadSha, inputs.Policy, selected) { Pr = ctx.Pr, SourcePublicationRunId = ctx.RunId }, ct).ConfigureAwait(false);
                }
            }
            ctx.FixContinuation?.Selection.ValidateSourceReference(envelope);
        }

        var superseded = envelope.Progress.SourceSuperseded || !await HeadMatches().ConfigureAwait(false);
        if (superseded && !envelope.Progress.SourceSuperseded)
            await Save(envelope.Progress with { SourceSuperseded = true }).ConfigureAwait(false);

        // Pre-vote prevents a failed output set from leaving a stale approval. None deliberately does not reset a clean vote.
        var observations = snapshot.Run.FindingObservations!;
        var accepted = observations.Any(o => !o.PreviouslyKnown && o.Validation == FindingValidationStatus.Accepted
            && o.Verification != FindingVerificationStatus.Rejected);
        var criteria = snapshot.Narrative.AcceptanceCriteria ?? [];
        var unanswered = snapshot.UnansweredThreadIds?.Length > 0;
        var attention = accepted || observations.Any(o => o.Verification == FindingVerificationStatus.Failed)
            || snapshot.RequiredCriteriaIds.Any(id => !criteria.Any(v => v.WorkItemId == id))
            || criteria.Any(v => v.Status != AcStatus.Met) || snapshot.Uncertainties.Length > 0 || unanswered;
        if (!superseded && (attention || snapshot.Request!.CleanVote is not null))
        {
            await MutationGuard().ConfigureAwait(false);
            await source.SetReviewerVoteAsync(ctx.Pr, snapshot.User.Id,
                attention ? ReviewerVote.WaitingForAuthor : ReviewerVote.NoResponse, ct).ConfigureAwait(false);
        }

        var delivery = new SourceReviewDelivery(source, store);
        foreach (var write in snapshot.Writes)
            await delivery.ApplyAsync(ctx, write.Id, superseded, ct).ConfigureAwait(false);
        envelope = (await store.GetSourcePublicationAsync(ctx.RunId, ct).ConfigureAwait(false))!;

        PublishSelectedDraftResult publication;
        if (superseded)
        {
            // Materialize the exact frozen intent, then reconcile/retire. No replanning or stale dispatch.
            foreach (var binding in envelope.FindingBindings)
                await store.CreateFindingPublicationIntentAsync(ctx.RunId, binding.Intent, ct).ConfigureAwait(false);
            publication = await publisher.ReconcileAsync(ctx.RunId,
                envelope.FindingBindings.Select(b => b.Intent.FindingId).ToArray(), Held, ct).ConfigureAwait(false);
            if (!publication.Accepted && publication.ErrorCode != "publication-retired")
                throw new InvalidOperationException("Source finding reconciliation pending: " + publication.ErrorCode);
        }
        else
        {
            publication = await publisher.PublishSourceAsync(ctx.RunId, Held, ct).ConfigureAwait(false);
            if (!publication.Accepted) throw new InvalidOperationException("Source findings pending: " + publication.ErrorCode);
        }
        var durable = (await store.GetRunAsync(ctx.RunId, ct).ConfigureAwait(false))!;
        if (envelope.FindingBindings.Any(b => !durable.Findings.Any(f => f.DedupeKey == b.Intent.DedupeKey
            && f.PublicationIntent == b.Intent && (f.Published || f.PublicationRetiredReason is not null))))
            throw new InvalidOperationException("Source finding effects remain unknown.");

        if (ctx.FixContinuation is not null)
        {
            if (superseded)
                ctx.FixContinuation = await FixSelectionAbandonment.MarkAsync(store, ctx.FixContinuation, Held, true, ct).ConfigureAwait(false);
            else
                await new BindReviewFixTargetsStage(source, store).ExecuteAsync(ctx, ct).ConfigureAwait(false);
        }

        if (envelope.Progress.SummaryBody is null && !superseded)
        {
            var currentKeys = observations.Where(o => !o.PreviouslyKnown && o.Validation == FindingValidationStatus.Accepted
                && o.Verification != FindingVerificationStatus.Rejected).Select(o => o.DedupeKey).ToHashSet(StringComparer.Ordinal);
            var findings = snapshot.Run.Findings.Where(f => currentKeys.Contains(f.DedupeKey))
                .Select(f => FindingEligibility.ReadPayload(f.FindingJson)).OfType<RichFinding>().ToArray();
            var result = new ReviewResult { Narrative = snapshot.Narrative, Findings = findings, Uncertainties = snapshot.Uncertainties,
                RuleBookVersion = snapshot.RuleBookVersion, ReviewDepth = snapshot.ReviewDepth ?? "agentic tool loop" };
            var current = observations.Where(o => !o.PreviouslyKnown).ToArray();
            var latest = await decisions.GetFindingDecisionsAsync(ctx.RunId, ct).ConfigureAwait(false);
            var available = current.Where(o => FindingEligibility.CanApprove(durable, o.Id.ToString("N"), DecisionOrigin.Human)).ToArray();
            FindingDecision? Decision(FindingObservation o) => latest.SingleOrDefault(d => d.FindingId == o.Id.ToString("N"));
            var pending = available.Count(o => Decision(o) is null or { State: FindingDecisionState.Pending });
            var deferred = available.Count(o => Decision(o)?.State == FindingDecisionState.Deferred);
            var humanRejected = available.Count(o => Decision(o) is { Origin: DecisionOrigin.Human, State: FindingDecisionState.Rejected });
            var failed = current.Count(o => o.Verification == FindingVerificationStatus.Failed);
            var unavailable = current.Count(o => o.Validation == FindingValidationStatus.Accepted
                && o.Verification is not (FindingVerificationStatus.Rejected or FindingVerificationStatus.Failed)
                && o.Comparison?.Status != FindingComparisonStatus.Duplicate
                && !FindingEligibility.CanApprove(durable, o.Id.ToString("N"), DecisionOrigin.Human));
            var rejected = current.Count(o => o.Validation == FindingValidationStatus.Rejected || o.Verification == FindingVerificationStatus.Rejected);
            var duplicate = current.Count(o => o.Comparison?.Status == FindingComparisonStatus.Duplicate
                || durable.Findings.Any(f => f.DedupeKey == o.DedupeKey
                    && FindingEligibility.ReadPayload(f.FindingJson)?.Comparison?.Status == FindingComparisonStatus.Duplicate));
            var posted = publication.Findings.Where(f => f.Status == PublishFindingStatus.Posted).Select(f => f.FindingId).ToHashSet(StringComparer.Ordinal);
            var roots = envelope.FindingBindings.Count(b => posted.Contains(b.Intent.FindingId) && b.Intent.Target.ExistingThreadId is null);
            var updates = envelope.FindingBindings.Count(b => posted.Contains(b.Intent.FindingId) && b.Intent.Target.ExistingThreadId is not null);
            var currentIdentities = current.Select(o => o.DedupeKey).ToHashSet(StringComparer.Ordinal);
            var carried = snapshot.Run.Findings.Count(f => !currentIdentities.Contains(f.DedupeKey));
            var planned = ctx.FixContinuation?.Progress.Count(p => !p.IsTerminal) ?? 0;
            var body = CommentFormatter.FormatSummary(result, [], snapshot.UnansweredThreadIds ?? [], snapshot.Run.Kind, appliedFixCount: 0)
                + $"\n\n### Publication snapshot\n\nAs of {clock.GetUtcNow():O}; reviewed head `{snapshot.Run.HeadSha}`. "
                + $"Run `{ctx.RunId}` — ReviewForge dashboard path: `/dashboard/runs/{ctx.RunId}`.\n\n"
                + $"ROOT deliveries: {roots}; UPDATE deliveries: {updates}; already observed: {publication.AlreadyPostedCount}; "
                + $"duplicate suppressed: {duplicate}; unknown: {publication.UnknownCount}.\n\n"
                + $"pending-human: {pending}; deferred: {deferred}; human-rejected: {humanRejected}; "
                + $"verification-failed: {failed}; evidence unavailable: {unavailable}; rejected candidates: {rejected}.\n\n"
                + $"Current candidates: {current.Length}; carried-forward identities: {carried}; fixes planned/pending continuation: {planned}. "
                + "Fix application has not been evaluated at this source boundary."
                + (!attention && snapshot.Request!.CleanVote is null ? "\n\nCleanRunVote=None: the prior vote was not reset or refreshed." : string.Empty)
                + $"\n\n<!-- reviewforge-source:{ctx.RunId:N}:{snapshot.Run.HeadSha} -->";
            await Save(envelope.Progress with { SummaryBody = body }).ConfigureAwait(false);
        }
        if (envelope.Progress.SummaryThreadId is null && envelope.Progress.SummaryBody is { } summary
            && (!superseded || envelope.Progress.SummaryAttempted && !envelope.Progress.SummaryNotAttempted))
        {
            var threads = await source.GetThreadsAsync(ctx.Pr, ct).ConfigureAwait(false);
            var user = await source.GetCurrentUserAsync(ct).ConfigureAwait(false);
            var evidence = envelope.Progress.SummaryNotAttempted ? null : threads.SingleOrDefault(t => t.Anchor is null && t.DedupeKey is null
                && t.Comments.FirstOrDefault(c => c.Origin != ThreadCommentOrigin.System) is { IsBot: true } root
                && root.AuthorId == snapshot.User.Id && user.Id == snapshot.User.Id && root.Text == summary);
            int id;
            if (evidence is not null) id = evidence.Id;
            else
            {
                if (envelope.Progress.SummaryAttempted && (!envelope.Progress.SummaryNotAttempted || envelope.Progress.SummaryAttemptRevision == 0))
                    throw new InvalidOperationException("Source summary attempt is unobserved.");
                if (superseded) throw new InvalidOperationException("Unexpected unattempted summary on superseded source.");
                var externalStarted = false;
                try
                {
                    await Save(envelope.Progress with { SummaryAttempted = true, SummaryNotAttempted = false,
                        SummaryAttemptRevision = checked(envelope.Revision + 1) }, reserve: true).ConfigureAwait(false);
                    await MutationGuard().ConfigureAwait(false);
                    externalStarted = true;
                    id = await source.PostGeneralCommentAsync(ctx.Pr, summary, null, ct).ConfigureAwait(false);
                }
                catch when (!externalStarted && reservation is not null)
                {
                    // Only the successfully returned reservation is ours; a changed revision stays unknown.
                    using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await store.AdvanceSourcePublicationAsync(ctx.RunId, reservation.Revision,
                        reservation.Progress with { SummaryNotAttempted = true }, audit.Token).ConfigureAwait(false);
                    throw;
                }
            }
            using (var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            {
                var current = (await store.GetSourcePublicationAsync(ctx.RunId, audit.Token).ConfigureAwait(false))!;
                envelope = await store.AdvanceSourcePublicationAsync(ctx.RunId, current.Revision,
                    current.Progress with { SummaryAttempted = true, SummaryThreadId = id }, audit.Token).ConfigureAwait(false);
                ctx.SourcePublication = envelope;
            }
            Guard();
        }
        if (!superseded)
        {
            if (!attention)
            {
                await MutationGuard().ConfigureAwait(false);
                await source.SetThreadStatusAsync(ctx.Pr, envelope.Progress.SummaryThreadId!.Value, ReviewThreadStatus.Closed, ct).ConfigureAwait(false);
            }
            if (attention || snapshot.Request!.CleanVote is not null)
            {
                await MutationGuard().ConfigureAwait(false);
                await source.SetReviewerVoteAsync(ctx.Pr, snapshot.User.Id,
                    attention ? ReviewerVote.WaitingForAuthor : snapshot.Request!.CleanVote!.Value, ct).ConfigureAwait(false);
            }
        }
        Guard();
        if (superseded)
            await store.SaveRunAsync(durable with { CompletedAt = clock.GetUtcNow(), Success = false }, ct).ConfigureAwait(false);
        else
            await store.CompleteRunAsync(ctx.RunId, ctx.Pr, snapshot.Run.HeadSha, snapshot.Run.StartedAt, clock.GetUtcNow(), ct).ConfigureAwait(false);
        await Save(envelope.Progress with { SourceReviewPersisted = true, SourceCompleted = true }).ConfigureAwait(false);
        ctx.SourceReviewPersisted = true;
    }
}

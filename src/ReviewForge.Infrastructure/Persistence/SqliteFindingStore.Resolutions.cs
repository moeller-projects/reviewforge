using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Commits;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    public async Task<ReviewRun?> GetLastCompletedResolveRunAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        // SQLite cannot order DateTimeOffset values; filter in SQL and order the per-PR candidates in memory.
        var candidates = await db.Runs
            .AsNoTracking()
            .Where(r => r.Org == pr.Org && r.Project == pr.Project && r.RepositoryId == pr.RepositoryId
                        && r.PrId == pr.PrId && r.Pipeline == "Resolve"
                        && r.CompletedAt != null && r.Success)
            .ToListAsync(ct).ConfigureAwait(false);
        var run = candidates.OrderByDescending(r => r.StartedAt).FirstOrDefault();
        return run is null
            ? null
            : new ReviewRun(run.Id, pr, run.HeadSha, Enum.Parse<ReviewKind>(run.Kind),
                run.StartedAt, run.CompletedAt, run.Success, [], run.LastObservedCommentAt, run.Pipeline,
                ReadObservations(run.FindingObservationsJson));
    }

    public async Task<IReadOnlyList<ResolveAction>> GetResolveActionsAsync(
        PrKey pr, IReadOnlyCollection<int> threadIds, CancellationToken ct)
    {
        await using var db = CreateContext();
        var query = db.ResolveActions.Where(a => a.Org == pr.Org && a.Project == pr.Project
                                                                 && a.RepositoryId == pr.RepositoryId && a.PrId == pr.PrId);
        if (threadIds.Count > 0)
        {
            query = query.Where(a => threadIds.Contains(a.ThreadId));
        }

        var rows = await query.OrderBy(a => a.Id).ToListAsync(ct).ConfigureAwait(false);
        return
        [
            .. rows.Select(a => new ResolveAction(a.Id, a.RunId, a.ThreadId,
                Enum.Parse<TriageVerdict>(a.Verdict), Enum.Parse<ResolutionOutcome>(a.Outcome),
                a.CommitSha, a.ReplyPosted, a.CreatedAt, a.ReplyText, a.ReplyAttempted))
        ];
    }

    public async Task SaveResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await UpsertResolveActionsAsync(db, pr, runId, actions, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task SaveRejectedResolveActionsAsync(
        PrKey pr, Guid runId, IReadOnlyList<ResolveAction> actions, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var previous = await db.ResolveActions.AsNoTracking().Where(a => a.Org == pr.Org && a.Project == pr.Project
            && a.RepositoryId == pr.RepositoryId && a.PrId == pr.PrId && a.RunId == runId).ToListAsync(ct).ConfigureAwait(false);
        var canonical = await db.PushedFixes.AsNoTracking().Where(p => p.Org == pr.Org && p.Project == pr.Project
            && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.RunId == runId).ToListAsync(ct).ConfigureAwait(false);
        RejectedResolveBatch.Validate(runId, actions,
            previous.Select(a => new ResolveAction(a.Id, a.RunId, a.ThreadId, Enum.Parse<TriageVerdict>(a.Verdict),
                Enum.Parse<ResolutionOutcome>(a.Outcome), a.CommitSha, a.ReplyPosted, a.CreatedAt, a.ReplyText, a.ReplyAttempted)).ToArray(),
            canonical.Select(p => new PushedFix(p.Id, p.RunId, p.DedupeKey, p.CommitSha, p.CommitSubject,
                p.ThreadId, p.Pushed, p.AiDrafted, p.ReplyPosted, p.CreatedAt)).ToArray());
        await UpsertResolveActionsAsync(db, pr, runId, actions, ct).ConfigureAwait(false);
        await AbandonPushedFixesAsync(db, pr, runId, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task UpsertResolveActionsAsync(FindingStoreDbContext db, PrKey pr, Guid runId,
        IReadOnlyList<ResolveAction> actions, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            var existing = await db.ResolveActions.FirstOrDefaultAsync(a =>
                a.Org == pr.Org && a.Project == pr.Project && a.RepositoryId == pr.RepositoryId
                && a.PrId == pr.PrId && a.ThreadId == action.ThreadId, ct).ConfigureAwait(false);
            if (existing is null)
            {
                db.ResolveActions.Add(new ResolveActionEntity
                {
                    RunId = runId, Org = pr.Org, Project = pr.Project, RepositoryId = pr.RepositoryId,
                    PrId = pr.PrId, ThreadId = action.ThreadId, Verdict = action.Verdict.ToString(),
                    Outcome = action.Outcome.ToString(), CommitSha = action.CommitSha, ReplyPosted = false,
                    CreatedAt = action.CreatedAt == default ? DateTimeOffset.UtcNow : action.CreatedAt,
                    ReplyText = action.ReplyText
                });
            }
            else
            {
                if (existing.RunId != runId && !existing.ReplyPosted)
                    throw new InvalidOperationException("Another run has an unreplied resolve outcome.");
                if (existing.RunId == runId && existing.ReplyAttempted)
                {
                    if (existing.ReplyText != action.ReplyText || existing.CommitSha != action.CommitSha
                        || existing.Outcome != action.Outcome.ToString() || existing.Verdict != action.Verdict.ToString())
                        throw new InvalidOperationException("Attempted resolve reply bindings are immutable.");
                    continue;
                }
                existing.ReplyAttempted = false;
                existing.RunId = runId;
                existing.Verdict = action.Verdict.ToString();
                existing.Outcome = action.Outcome.ToString();
                existing.CommitSha = action.CommitSha;
                existing.ReplyPosted = false;
                existing.CreatedAt = action.CreatedAt == default ? DateTimeOffset.UtcNow : action.CreatedAt;
                existing.ReplyText = action.ReplyText;
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkResolveActionReplyAttemptedAsync(int id, CancellationToken ct)
    {
        await using var db = CreateContext();
        var changed = await db.ResolveActions.Where(a => a.Id == id && a.ReplyText != null)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ReplyAttempted, true), ct).ConfigureAwait(false);
        if (changed != 1) throw new InvalidOperationException("Missing durable resolve reply body.");
    }

    public async Task MarkResolveActionRepliedAsync(int id, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.ResolveActions.Where(a => a.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.ReplyPosted, true), ct)
            .ConfigureAwait(false);
    }
}

using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    public async Task SavePushedFixesAsync(PrKey pr, Guid runId, IReadOnlyList<PushedFix> fixes, CancellationToken ct)
    {
        await using var db = CreateContext();
        foreach (var fix in fixes)
        {
            db.PushedFixes.Add(new PushedFixEntity
            {
                RunId = runId,
                Org = pr.Org,
                Project = pr.Project,
                RepositoryId = pr.RepositoryId,
                PrId = pr.PrId,
                DedupeKey = fix.DedupeKey,
                CommitSha = fix.CommitSha,
                CommitSubject = fix.CommitSubject,
                ThreadId = fix.ThreadId,
                Pushed = false,
                AiDrafted = fix.AiDrafted,
                ReplyPosted = false,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PushedFix>> GetPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        var rows = await db.PushedFixes.AsNoTracking()
            .Where(p => p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
                && p.PrId == pr.PrId && p.RunId == runId)
            .OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(p => new PushedFix(p.Id, p.RunId, p.DedupeKey, p.CommitSha, p.CommitSubject,
            p.ThreadId, p.Pushed, p.AiDrafted, p.ReplyPosted, p.CreatedAt)).ToArray();
    }

    public async Task<IReadOnlyList<PushedFix>> GetUnconfirmedPushedFixesAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var rows = await db.PushedFixes.AsNoTracking()
            .Where(p => p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
                && p.PrId == pr.PrId && !p.Pushed)
            .OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(p => new PushedFix(p.Id, p.RunId, p.DedupeKey, p.CommitSha, p.CommitSubject,
            p.ThreadId, p.Pushed, p.AiDrafted, p.ReplyPosted, p.CreatedAt)).ToArray();
    }

    public async Task ConfirmPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.PushedFixes
            .Where(p => p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
                        && p.PrId == pr.PrId && p.RunId == runId && !p.Pushed)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Pushed, true), ct)
            .ConfigureAwait(false);
    }

    public async Task AbandonPushedFixesAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await AbandonPushedFixesAsync(db, pr, runId, ct).ConfigureAwait(false);
    }

    private static async Task AbandonPushedFixesAsync(FindingStoreDbContext db, PrKey pr, Guid runId, CancellationToken ct)
    {
        await db.PushedFixes
            .Where(p => p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
                        && p.PrId == pr.PrId && p.RunId == runId && !p.Pushed)
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PushedFix>> GetUnrepliedPushedFixesAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var rows = await db.PushedFixes
            .Where(p => p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
                        && p.PrId == pr.PrId && p.Pushed && !p.ReplyPosted)
            .OrderBy(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. rows.Select(p => new PushedFix(
                p.Id, p.RunId, p.DedupeKey, p.CommitSha, p.CommitSubject, p.ThreadId, p.Pushed, p.AiDrafted, p.ReplyPosted, p.CreatedAt))
        ];
    }

    public async Task MarkPushedFixRepliedAsync(int pushedFixId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.PushedFixes
            .Where(p => p.Id == pushedFixId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ReplyPosted, true), ct)
            .ConfigureAwait(false);
    }
}

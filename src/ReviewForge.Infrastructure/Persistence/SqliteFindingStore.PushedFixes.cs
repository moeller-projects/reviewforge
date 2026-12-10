using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    public async Task<IReadOnlyList<PrKey>> GetPendingPushedFixPrsAsync(
        PrKey? after, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var pageSize = Math.Min(limit, 100);
        await using var db = CreateContext();
        var query = db.PushedFixes.AsNoTracking().Where(p => !p.Pushed || !p.ReplyPosted);
        if (after is { } cursor)
        {
            query = query.Where(p => string.Compare(p.Org, cursor.Org) > 0
                || (p.Org == cursor.Org && string.Compare(p.Project, cursor.Project) > 0)
                || (p.Org == cursor.Org && p.Project == cursor.Project && string.Compare(p.RepositoryId, cursor.RepositoryId) > 0)
                || (p.Org == cursor.Org && p.Project == cursor.Project && p.RepositoryId == cursor.RepositoryId && p.PrId > cursor.PrId));
        }

        var rows = await query
            .Select(p => new {p.Org, p.Project, p.RepositoryId, p.PrId})
            .Distinct()
            .OrderBy(p => p.Org).ThenBy(p => p.Project).ThenBy(p => p.RepositoryId).ThenBy(p => p.PrId)
            .Take(pageSize)
            .ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(p => new PrKey(p.Org, p.Project, p.RepositoryId, p.PrId)).ToArray();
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

using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    private static readonly JsonSerializerOptions ResolvePushJsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<ResolvePushIntent?> GetResolvePushIntentAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        var row = await db.ResolvePushIntents.AsNoTracking().FirstOrDefaultAsync(p =>
            p.Org == pr.Org && p.Project == pr.Project && p.RepositoryId == pr.RepositoryId
            && p.PrId == pr.PrId && p.RunId == runId, ct).ConfigureAwait(false);
        return row is null ? null : ToResolvePushIntent(row);
    }

    public async Task SaveResolvePushIntentAsync(PrKey pr, ResolvePushIntent intent, CancellationToken ct)
    {
        ValidateResolvePushIntent(intent);
        await using var db = CreateContext();
        if (await db.ResolvePushIntents.AnyAsync(p => p.Org == pr.Org && p.Project == pr.Project
                && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.RunId == intent.RunId, ct)
            .ConfigureAwait(false))
            throw new InvalidOperationException("Resolve push intent already exists; it is immutable.");

        db.ResolvePushIntents.Add(new ResolvePushIntentEntity
        {
            RunId = intent.RunId,
            Org = pr.Org,
            Project = pr.Project,
            RepositoryId = pr.RepositoryId,
            PrId = pr.PrId,
            PinnedHeadSha = intent.PinnedHeadSha,
            BranchName = intent.BranchName,
            CommitShasJson = JsonSerializer.Serialize(intent.CommitShas, ResolvePushJsonOptions),
            ActionsJson = JsonSerializer.Serialize(intent.Actions, ResolvePushJsonOptions),
            SummaryText = intent.SummaryText,
            CloseSummary = intent.CloseSummary,
            CreatedAt = intent.CreatedAt,
            RepliedThreadIdsJson = "[]",
            ActionCount = intent.Actions.Count,
        });
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task ConfirmResolvePushIntentAsync(PrKey pr, Guid runId, DateTimeOffset confirmedAt, CancellationToken ct)
    {
        await using var db = CreateContext();
        var row = await db.ResolvePushIntents.FirstOrDefaultAsync(p => p.Org == pr.Org && p.Project == pr.Project
            && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.RunId == runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Resolve push intent does not exist.");
        row.ConfirmedAt ??= confirmedAt;
        foreach (var action in Deserialize<ResolvePushIntentAction[]>(row.ActionsJson, "reply actions"))
        {
            var existing = await db.ResolveActions.FirstOrDefaultAsync(a => a.Org == pr.Org && a.Project == pr.Project
                && a.RepositoryId == pr.RepositoryId && a.PrId == pr.PrId && a.ThreadId == action.ThreadId, ct)
                .ConfigureAwait(false);
            if (existing is not null && existing.CreatedAt >= row.CreatedAt) continue;
            if (existing is null)
            {
                existing = new ResolveActionEntity
                {
                    Org = pr.Org, Project = pr.Project, RepositoryId = pr.RepositoryId,
                    PrId = pr.PrId, ThreadId = action.ThreadId,
                    Verdict = action.Verdict.ToString(), Outcome = action.Outcome.ToString(),
                };
                db.ResolveActions.Add(existing);
            }
            existing.RunId = runId;
            existing.Verdict = action.Verdict.ToString();
            existing.Outcome = action.Outcome.ToString();
            existing.CommitSha = action.CommitSha;
            existing.CreatedAt = row.CreatedAt;
            existing.ReplyText = action.ReplyText;
            // Publication belongs exclusively to the immutable intent, not the mutable reply loop.
            existing.ReplyPosted = true;
        }
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<PrKey>> GetPendingResolvePushIntentPrsAsync(
        PrKey? after, int limit, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        var pageSize = Math.Min(limit, 100);
        await using var db = CreateContext();
        var query = db.ResolvePushIntents.AsNoTracking().Where(p => p.ConfirmedAt == null
            || !p.SummaryPosted || p.ReplyCount < p.ActionCount);
        if (after is { } cursor)
        {
            query = query.Where(p => string.Compare(p.Org, cursor.Org) > 0
                || (p.Org == cursor.Org && string.Compare(p.Project, cursor.Project) > 0)
                || (p.Org == cursor.Org && p.Project == cursor.Project && string.Compare(p.RepositoryId, cursor.RepositoryId) > 0)
                || (p.Org == cursor.Org && p.Project == cursor.Project && p.RepositoryId == cursor.RepositoryId && p.PrId > cursor.PrId));
        }

        var rows = await query.Select(p => new {p.Org, p.Project, p.RepositoryId, p.PrId})
            .Distinct().OrderBy(p => p.Org).ThenBy(p => p.Project).ThenBy(p => p.RepositoryId).ThenBy(p => p.PrId)
            .Take(pageSize).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(p => new PrKey(p.Org, p.Project, p.RepositoryId, p.PrId)).ToArray();
    }

    public async Task<IReadOnlyList<ResolvePushIntent>> GetUnconfirmedResolvePushIntentsAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var rows = await db.ResolvePushIntents.AsNoTracking().Where(p => p.Org == pr.Org && p.Project == pr.Project
            && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.ConfirmedAt == null)
            .OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToResolvePushIntent).ToArray();
    }

    public async Task<IReadOnlyList<ResolvePushIntent>> GetUnrepliedResolvePushIntentsAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var rows = await db.ResolvePushIntents.AsNoTracking().Where(p => p.Org == pr.Org && p.Project == pr.Project
            && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.ConfirmedAt != null
            && (!p.SummaryPosted || p.ReplyCount < p.ActionCount))
            .OrderBy(p => p.Id).ToListAsync(ct).ConfigureAwait(false);
        return rows.Select(ToResolvePushIntent).ToArray();
    }

    public async Task MarkResolvePushIntentReplyPostedAsync(PrKey pr, Guid runId, int threadId, CancellationToken ct)
    {
        await using var db = CreateContext();
        var row = await FindResolvePushIntentAsync(db, pr, runId, ct).ConfigureAwait(false);
        var replied = Deserialize<int[]>(row.RepliedThreadIdsJson, "replied thread ids");
        var actions = Deserialize<ResolvePushIntentAction[]>(row.ActionsJson, "reply actions");
        if (!actions.Any(action => action.ThreadId == threadId))
            throw new InvalidOperationException("Resolve push intent does not contain the thread.");
        if (replied.Contains(threadId)) return;
        row.RepliedThreadIdsJson = JsonSerializer.Serialize(replied.Append(threadId).Order().ToArray(), ResolvePushJsonOptions);
        row.ReplyCount = replied.Length + 1;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task MarkResolvePushIntentSummaryPostedAsync(PrKey pr, Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        var row = await FindResolvePushIntentAsync(db, pr, runId, ct).ConfigureAwait(false);
        if (row.SummaryPosted) return;
        row.SummaryPosted = true;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private static async Task<ResolvePushIntentEntity> FindResolvePushIntentAsync(
        FindingStoreDbContext db, PrKey pr, Guid runId, CancellationToken ct)
        => await db.ResolvePushIntents.FirstOrDefaultAsync(p => p.Org == pr.Org && p.Project == pr.Project
            && p.RepositoryId == pr.RepositoryId && p.PrId == pr.PrId && p.RunId == runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Resolve push intent does not exist.");

    private static ResolvePushIntent ToResolvePushIntent(ResolvePushIntentEntity row)
    {
        var replied = Deserialize<int[]>(row.RepliedThreadIdsJson, "replied thread ids");
        return new ResolvePushIntent(row.RunId, row.PinnedHeadSha, row.BranchName,
            Deserialize<string[]>(row.CommitShasJson, "commit SHAs"),
            Deserialize<ResolvePushIntentAction[]>(row.ActionsJson, "reply actions"),
            row.SummaryText, row.CloseSummary, row.CreatedAt, row.ConfirmedAt,
            replied.ToHashSet(), row.SummaryPosted);
    }

    private static T Deserialize<T>(string json, string field)
        => JsonSerializer.Deserialize<T>(json, ResolvePushJsonOptions)
           ?? throw new InvalidOperationException($"Resolve push intent has invalid {field} JSON.");

    private static void ValidateResolvePushIntent(ResolvePushIntent intent)
    {
        if (intent.RunId == Guid.Empty || string.IsNullOrWhiteSpace(intent.PinnedHeadSha)
            || string.IsNullOrWhiteSpace(intent.BranchName) || intent.CommitShas.Count == 0
            || intent.Actions.Count == 0 || intent.Actions.Count > ResolvePushIntent.MaxActions
            || intent.Actions.Sum(action => (long) action.ReplyText.Length) + intent.SummaryText.Length > ResolvePushIntent.MaxReplyPayloadChars
            || intent.Actions.Select(action => action.ThreadId).Distinct().Count() != intent.Actions.Count
            || intent.Actions.Any(action => action.ThreadId <= 0 || string.IsNullOrWhiteSpace(action.CommitSha)
                || string.IsNullOrWhiteSpace(action.ReplyText)))
            throw new ArgumentException("Resolve push intent is incomplete or exceeds the durable reply limit.", nameof(intent));
        if (intent.ConfirmedAt is not null || intent.RepliedThreadIds.Count != 0 || intent.SummaryPosted)
            throw new ArgumentException("A new Resolve push intent must be unconfirmed and unreplied.", nameof(intent));
    }
}

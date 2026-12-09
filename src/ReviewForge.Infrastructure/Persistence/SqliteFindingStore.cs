using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Persistence;

/// <summary>
/// EF Core SQLite finding store. Apply pending migrations with
/// <see cref="SqliteDatabaseInitializer"/> before the store is used.
/// WAL journal mode plus a per-connection busy_timeout (both applied by
/// <see cref="SqliteConnectionPragmasInterceptor"/> on every opened connection) let
/// multiple workers read and write the same database without SQLITE_BUSY failures.
/// Use <see cref="StoreJournalMode.Delete"/> on filesystems without POSIX advisory locks.
/// </summary>
public sealed partial class SqliteFindingStore : IFindingStore, IFindingDecisionStore, IRunHistoryStore
{
    private readonly DbContextOptions<FindingStoreDbContext> _Options;
    private static readonly JsonSerializerOptions ObservationJsonOptions = new(JsonSerializerDefaults.Web);

    private static IReadOnlyList<FindingObservation>? ReadObservations(string? json)
        => json is null ? null : JsonSerializer.Deserialize<FindingObservation[]>(json, ObservationJsonOptions);

    public SqliteFindingStore(string connectionString, StoreJournalMode journalMode = StoreJournalMode.Wal)
    {
        _Options = SqliteDatabaseInitializer.CreateOptions(connectionString, journalMode);
    }

    public async Task<IReadOnlyList<RunSummary>> GetRunSummariesAsync(IReadOnlyCollection<CurrentHeadQuery> heads,
        IReadOnlyCollection<Guid> observedRunIds, IReadOnlyCollection<Guid> detailRunIds, CancellationToken ct)
    {
        var result = new List<RunSummary>();
        await using var db = CreateContext();
        foreach (var batch in heads.Distinct().Chunk(100))
        {
            await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = db.Database.GetDbConnection().CreateCommand();
            var values = new List<string>();
            for (var i = 0; i < batch.Length; i++)
            {
                var h = batch[i];
                values.Add($"($o{i},$p{i},$r{i},$n{i},$h{i})");
                foreach (var (name, value) in new (string, object)[] {
                    ($"$o{i}", h.Pr.Org), ($"$p{i}", h.Pr.Project), ($"$r{i}", h.Pr.RepositoryId),
                    ($"$n{i}", h.Pr.PrId), ($"$h{i}", h.HeadSha) })
                {
                    var parameter = cmd.CreateParameter();
                    parameter.ParameterName = name;
                    parameter.Value = value;
                    cmd.Parameters.Add(parameter);
                }
            }
            var live = cmd.CreateParameter();
            live.ParameterName = "$live";
            live.Value = JsonSerializer.Serialize(observedRunIds.Select(id => id.ToString().ToUpperInvariant()));
            cmd.Parameters.Add(live);
            var details = cmd.CreateParameter();
            details.ParameterName = "$details";
            details.Value = JsonSerializer.Serialize(detailRunIds.Select(id => id.ToString().ToUpperInvariant()));
            cmd.Parameters.Add(details);
            var prefix = cmd.CreateParameter();
            prefix.ParameterName = "$prefix";
            prefix.Value = AppliedFix.CommandKeyPrefix;
            cmd.Parameters.Add(prefix);
            // Indexed PR join, SQL ranking (no arbitrary history limit), scalar count only on selected runs.
            // Excluding live IDs BEFORE ranking lets a tracker correction reveal the preceding success.
            cmd.CommandText = $"""
                WITH wanted(Org,Project,RepositoryId,PrId,HeadSha) AS (VALUES {string.Join(',', values)}),
                candidates AS (
                    SELECT r.*, w.HeadSha AS CurrentHead,
                           r.Id IN (SELECT value FROM json_each($live)) AS IsLive
                    FROM Runs r JOIN wanted w ON r.Org=w.Org AND r.Project=w.Project
                        AND r.RepositoryId=w.RepositoryId AND r.PrId=w.PrId
                ), ranked AS (
                    SELECT Id,
                        ROW_NUMBER() OVER (PARTITION BY Org,Project,RepositoryId,PrId
                            ORDER BY StartedAtUtcTicks DESC, Id DESC) AS AttemptRank,
                        ROW_NUMBER() OVER (PARTITION BY Org,Project,RepositoryId,PrId,Success,CompletedAt IS NOT NULL
                            ORDER BY StartedAtUtcTicks DESC, Id DESC) AS OutcomeRank
                    FROM candidates WHERE Pipeline='Review' AND HeadSha=CurrentHead AND NOT IsLive
                ), pr_ranked AS (
                    SELECT Id, ROW_NUMBER() OVER (PARTITION BY Org,Project,RepositoryId,PrId
                        ORDER BY StartedAtUtcTicks DESC, Id DESC) AS PrRank
                    FROM candidates WHERE Pipeline='Review' AND NOT IsLive
                ), incomplete_ranked AS (
                    SELECT Id, ROW_NUMBER() OVER (PARTITION BY Org,Project,RepositoryId,PrId
                        ORDER BY StartedAtUtcTicks DESC, Id DESC) AS IncompleteRank
                    FROM candidates WHERE CompletedAt IS NULL AND NOT IsLive
                )
                SELECT c.Id,c.Org,c.Project,c.RepositoryId,c.PrId,c.HeadSha,c.Pipeline,c.StartedAt,c.CompletedAt,c.Success,
                    (SELECT COUNT(*) FROM Findings f WHERE f.RunId=c.Id
                        AND substr(f.DedupeKey,1,length($prefix)) != $prefix)
                FROM candidates c LEFT JOIN ranked k ON c.Id=k.Id
                    LEFT JOIN pr_ranked p ON c.Id=p.Id LEFT JOIN incomplete_ranked i ON c.Id=i.Id
                WHERE c.Id IN (SELECT value FROM json_each($details)) OR p.PrRank=1 OR i.IncompleteRank=1 OR k.AttemptRank=1
                    OR (k.OutcomeRank=1 AND c.Success=1 AND c.CompletedAt IS NOT NULL)
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                result.Add(new(Guid.Parse(reader.GetString(0)),
                    new(reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4)),
                    reader.GetString(5), reader.GetString(6),
                    DateTimeOffset.Parse(reader.GetString(7), CultureInfo.InvariantCulture),
                    reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), CultureInfo.InvariantCulture),
                    reader.GetBoolean(9), reader.GetInt32(10)));
        }
        return result;
    }

    public async Task<PriorRun?> GetLastCompletedRunAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        // Single-row lookup: runs of one PR never overlap (in-flight claims), so
        // rowid order is completion order. Findings load in a second query — never the
        // whole run history.
        var id = await QuerySingleRunId(db,
            "SELECT Id FROM Runs " +
            "WHERE Org = $org AND Project = $project AND RepositoryId = $repo AND PrId = $prId " +
            "AND Pipeline = 'Review' AND CompletedAt IS NOT NULL AND Success = 1 " +
            "ORDER BY rowid DESC LIMIT 1",
            pr, ct).ConfigureAwait(false);
        if (id is null)
        {
            return null;
        }

        var run = await db.Runs
            .Include(r => r.Findings)
            .FirstAsync(r => r.Id == id.Value, ct);
        return new PriorRun(
            pr,
            run.HeadSha,
            run.CompletedAt!.Value,
            [
                .. run.Findings
                    .Where(f => !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))
                    .Select(f => f.DedupeKey)
            ],
            [
                .. run.Findings.Select(ReadFinding)
            ],
            run.LastObservedCommentAt);
    }

    /// <summary>The run row by id regardless of outcome, or null when unknown.</summary>
    public async Task<ReviewRun?> GetRunAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        return await ReadRunAsync(db, runId, ct).ConfigureAwait(false);
    }

    private static async Task<ReviewRun?> ReadRunAsync(FindingStoreDbContext db, Guid runId, CancellationToken ct)
    {
        var run = await db.Runs
            .Include(r => r.Findings)
            .FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null)
        {
            return null;
        }

        return new ReviewRun(
            run.Id,
            new PrKey(run.Org, run.Project, run.RepositoryId, run.PrId),
            run.HeadSha,
            Enum.Parse<ReviewKind>(run.Kind, ignoreCase: true),
            run.StartedAt,
            run.CompletedAt,
            run.Success,
            [
                .. run.Findings.Select(ReadFinding)
            ],
            run.LastObservedCommentAt,
            run.Pipeline,
            ReadObservations(run.FindingObservationsJson),
            run.DiagnosticsJson is null ? null : JsonSerializer.Deserialize<RunDiagnostics>(run.DiagnosticsJson, ObservationJsonOptions));
    }

    /// <summary>Runs one of the bounded rowid-ordered id queries against <paramref name="sql"/>.</summary>
    private static async Task<Guid?> QuerySingleRunId(
        FindingStoreDbContext db, string sql, PrKey pr, CancellationToken ct)
    {
        var ids = await QueryRunIds(db, sql, pr, limit: null, ct).ConfigureAwait(false);
        return ids.Count > 0 ? ids[0] : null;
    }

    private static async Task<List<Guid>> QueryRunIds(
        FindingStoreDbContext db, string sql, PrKey pr, int? limit, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            cmd.Parameters.Add(new SqliteParameter("$org", pr.Org));
            cmd.Parameters.Add(new SqliteParameter("$project", pr.Project));
            cmd.Parameters.Add(new SqliteParameter("$repo", pr.RepositoryId));
            cmd.Parameters.Add(new SqliteParameter("$prId", pr.PrId));
            if (limit is not null)
            {
                cmd.Parameters.Add(new SqliteParameter("$limit", limit.Value));
            }

            var ids = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                ids.Add(reader.GetGuid(0));
            }

            return ids;
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    public async Task PingAsync(CancellationToken ct)
    {
        await using var db = CreateContext();
        if (!await db.Database.CanConnectAsync(ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException("SQLite database connection failed.");
        }
    }

    public async Task<IReadOnlyList<string>> GetKnownDedupeKeysAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        return
        [
            .. await db.Findings
                .Where(f => !f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix))
                .Where(f => db.Runs.Any(r => r.Id == f.RunId
                                             && r.Org == pr.Org && r.Project == pr.Project
                                             && r.RepositoryId == pr.RepositoryId && r.PrId == pr.PrId))
                .Select(f => f.DedupeKey)
                .Distinct()
                .ToListAsync(ct)
        ];
    }

    public async Task<IReadOnlySet<long>> GetCommandedFixThreadIdsAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var keys = await db.Findings
            .Where(f => f.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix))
            .Where(f => db.Runs.Any(r => r.Id == f.RunId
                                         && r.Org == pr.Org && r.Project == pr.Project
                                         && r.RepositoryId == pr.RepositoryId && r.PrId == pr.PrId))
            .Select(f => f.DedupeKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return keys
            .Select(key => key[AppliedFix.CommandKeyPrefix.Length..])
            .Select(suffix => long.TryParse(suffix, out var id) ? (long?) id : null)
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .ToHashSet();
    }

    public async Task UpdateRunDiagnosticsAsync(Guid runId, RunDiagnostics diagnostics, CancellationToken ct)
    {
        await using var db = CreateContext();
        var json = JsonSerializer.Serialize(diagnostics, ObservationJsonOptions);
        await db.Runs.Where(r => r.Id == runId)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DiagnosticsJson, json), ct).ConfigureAwait(false);
    }

    public async Task SaveRunAsync(ReviewRun run, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        await SaveRunAsync(db, run, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    private static async Task SaveRunAsync(FindingStoreDbContext db, ReviewRun run, CancellationToken ct)
    {
        foreach (var finding in run.Findings) FindingPublicationRetirement.Validate(finding);
        var source = await ReadSourcePublicationAsync(db, run.Id, ct).ConfigureAwait(false);
        source?.ValidateStoredRun(run);
        var existing = await db.Runs
            .Include(r => r.Findings)
            .FirstOrDefaultAsync(r => r.Id == run.Id, ct);

        if (existing is null)
        {
            db.Runs.Add(new RunEntity
            {
                Id = run.Id,
                Org = run.Pr.Org,
                Project = run.Pr.Project,
                RepositoryId = run.Pr.RepositoryId,
                PrId = run.Pr.PrId,
                HeadSha = run.HeadSha,
                Kind = run.Kind.ToString(),
                Pipeline = run.Pipeline,
                FindingObservationsJson = run.FindingObservations is null ? null : JsonSerializer.Serialize(run.FindingObservations, ObservationJsonOptions),
                DiagnosticsJson = run.Diagnostics is null ? null : JsonSerializer.Serialize(run.Diagnostics, ObservationJsonOptions),
                StartedAt = run.StartedAt,
                StartedAtUtcTicks = run.StartedAt.UtcTicks,
                CompletedAt = run.CompletedAt,
                LastObservedCommentAt = run.LastObservedCommentAt,
                Success = run.Success,
                Findings = [.. run.Findings.Select(f => ToEntity(f, run.Id))],
            });
        }
        else
        {
            // Finalize an in-flight run: update completion, merge newly relevant finding rows.
            // Existing rows keep their ThreadId backfills (SetThreadIdAsync) — never overwritten.
            if (source is not null && existing.CompletedAt is not null && (run.CompletedAt is null || existing.Success))
                run = run with { CompletedAt = existing.CompletedAt, Success = existing.Success };
            existing.HeadSha = run.HeadSha;
            existing.Kind = run.Kind.ToString();
            existing.Pipeline = run.Pipeline;
            if (run.Diagnostics is not null)
                existing.DiagnosticsJson = JsonSerializer.Serialize(run.Diagnostics, ObservationJsonOptions);
            // Reaper/legacy callers without a snapshot must not erase a captured shell.
            if (run.FindingObservations is not null)
            {
                var operations = existing.Findings.Where(f => f.PublicationIntentJson is not null).ToDictionary(f => f.DedupeKey, StringComparer.Ordinal);
                existing.FindingObservationsJson = JsonSerializer.Serialize(run.FindingObservations.Select(o =>
                    o.DedupeKey is { } key && operations.TryGetValue(key, out var row)
                        ? o with { PublicationAttempted = row.PublicationAttempted,
                            NewlyPosted = row.Published && ReadPublicationIntent(row.PublicationIntentJson)!.Target.ExistingThreadId is null }
                        : o).ToArray(), ObservationJsonOptions);
            }
            existing.CompletedAt = run.CompletedAt;
            existing.LastObservedCommentAt = run.LastObservedCommentAt;
            existing.Success = run.Success;
            var knownKeys = existing.Findings.Select(f => f.DedupeKey).ToHashSet(StringComparer.Ordinal);
            foreach (var finding in run.Findings.Where(f => !knownKeys.Contains(f.DedupeKey)))
            {
                existing.Findings.Add(ToEntity(finding, run.Id));
            }
        }

        await db.SaveChangesAsync(ct);
    }

    public async Task CompleteRunAsync(Guid runId, PrKey pr, string headSha, DateTimeOffset startedAt,
        DateTimeOffset completedAt, CancellationToken ct)
    {
        await using var db = CreateContext();
        var updated = await db.Runs.Where(r => r.Id == runId && r.Org == pr.Org && r.Project == pr.Project
                && r.RepositoryId == pr.RepositoryId && r.PrId == pr.PrId && r.HeadSha == headSha && r.StartedAt == startedAt)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Success, true)
                .SetProperty(r => r.CompletedAt, r => r.Success && r.CompletedAt != null ? r.CompletedAt : completedAt), ct).ConfigureAwait(false);
        if (updated != 1) throw new InvalidOperationException("Source completion identity conflicts with the stored run.");
    }

    private static StoredFinding ReadFinding(FindingEntity f)
    {
        var finding = new StoredFinding(f.DedupeKey, f.RuleId, f.Severity, f.Title, f.FilePath, f.Line, f.ThreadId,
            f.AppliedFixJson, f.FindingJson, f.Published, f.PublicationAttempted, ReadPublicationIntent(f.PublicationIntentJson), f.PublicationRetiredReason);
        FindingPublicationRetirement.Validate(finding);
        return finding;
    }

    private static FindingEntity ToEntity(StoredFinding f, Guid runId) => new()
    {
        RunId = runId,
        DedupeKey = f.DedupeKey,
        RuleId = f.RuleId,
        Severity = f.Severity,
        Title = f.Title,
        FilePath = f.FilePath,
        Line = f.Line,
        ThreadId = f.ThreadId,
        AppliedFixJson = f.AppliedFixJson,
        FindingJson = f.FindingJson,
        Published = f.Published,
        PublicationAttempted = f.PublicationAttempted,
        PublicationRetiredReason = f.PublicationRetiredReason,
        PublicationIntentJson = f.PublicationIntent is null ? null : JsonSerializer.Serialize(f.PublicationIntent, ObservationJsonOptions),
    };

    public async Task SetThreadIdAsync(Guid runId, string dedupeKey, int threadId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await db.Findings
            .Where(f => f.RunId == runId && f.DedupeKey == dedupeKey)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.ThreadId, threadId), ct);
    }

    public async Task MarkFindingPublishedAsync(Guid runId, string dedupeKey, int? threadId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        if (await db.Findings.AnyAsync(f => f.RunId == runId && f.DedupeKey == dedupeKey && f.PublicationRetiredReason != null, ct).ConfigureAwait(false))
            throw new InvalidOperationException("Publication operation is retired.");
        await db.Findings.Where(f => f.RunId == runId && f.DedupeKey == dedupeKey)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.Published, true)
                .SetProperty(f => f.ThreadId, f => threadId ?? f.ThreadId), ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public Task SetFindingPublicationAttemptedAsync(Guid runId, string dedupeKey, bool attempted, CancellationToken ct)
        => SetPublicationAttemptAsync(runId, dedupeKey, attempted, null, ct);

    public Task AttemptFindingPublicationAsync(Guid runId, FindingPublicationIntent intent, CancellationToken ct)
        => SetPublicationAttemptAsync(runId, intent.DedupeKey, true, intent, ct);

    private async Task SetPublicationAttemptAsync(Guid runId, string dedupeKey, bool attempted, FindingPublicationIntent? expected, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.Include(r => r.Findings).SingleOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        var findings = run?.Findings.Where(f => f.DedupeKey == dedupeKey).ToArray();
        if (findings is null || findings.Length == 0)
            throw new InvalidOperationException("Publication finding is not stored in this run.");
        if (expected is not null && (run!.HeadSha != expected.HeadSha || findings.Any(f => ReadPublicationIntent(f.PublicationIntentJson) != expected)))
            throw new InvalidOperationException("Publication intent changed or is missing.");
        if (findings.Any(f => f.PublicationRetiredReason is not null || !attempted && f.Published))
            throw new InvalidOperationException("Publication operation is retired.");
        foreach (var finding in findings) finding.PublicationAttempted = attempted;
        if (ReadObservations(run!.FindingObservationsJson) is { } observations)
            run.FindingObservationsJson = JsonSerializer.Serialize(observations.Select(o => o.DedupeKey == dedupeKey
                ? o with { PublicationAttempted = attempted } : o).ToArray(), ObservationJsonOptions);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task RecordFindingPublicationAsync(Guid runId, string dedupeKey, int threadId, bool newlyPosted, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.Include(r => r.Findings).SingleAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        var findings = run.Findings.Where(f => f.DedupeKey == dedupeKey).ToArray();
        if (findings.Length == 0) throw new InvalidOperationException("Publication finding is not stored in this run.");
        foreach (var finding in findings)
        {
            if (ReadPublicationIntent(finding.PublicationIntentJson) is { } intent)
            {
                if (finding.PublicationRetiredReason is not null || !finding.PublicationAttempted || finding.Published && finding.ThreadId != threadId ||
                    intent.Target.ExistingThreadId is { } target && target != threadId)
                    throw new InvalidOperationException("Receipt does not match an attempted operation.");
                newlyPosted = intent.Target.ExistingThreadId is null;
            }
            finding.Published = true;
            finding.ThreadId = threadId;
        }
        if (newlyPosted && ReadObservations(run.FindingObservationsJson) is { } observations)
            run.FindingObservationsJson = JsonSerializer.Serialize(observations.Select(o => o.DedupeKey == dedupeKey
                ? o with { NewlyPosted = true } : o).ToArray(), ObservationJsonOptions);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ReviewRun>> GetRecentRunsAsync(PrKey pr, int count, CancellationToken ct)
    {
        await using var db = CreateContext();
        // Bounded in SQL: rowid DESC matches completion order per PR (runs of one
        // PR never overlap), then findings load only for the selected runs.
        var ids = await QueryRunIds(db,
            "SELECT Id FROM Runs " +
            "WHERE Org = $org AND Project = $project AND RepositoryId = $repo AND PrId = $prId " +
            "ORDER BY rowid DESC LIMIT $limit",
            pr, Math.Clamp(count, 0, 500), ct).ConfigureAwait(false);
        if (ids.Count == 0)
        {
            return [];
        }

        var runs = await db.Runs
            .Include(r => r.Findings)
            .Where(r => ids.Contains(r.Id))
            .ToListAsync(ct);

        // Preserve the SQL order; per-PR runs never overlap, so this matches the previous
        // OrderByDescending(StartedAt) semantics exactly.
        return
        [
            .. runs
                .OrderBy(r => ids.IndexOf(r.Id))
                .Select(r => new ReviewRun(
                    r.Id, pr, r.HeadSha, Enum.Parse<ReviewKind>(r.Kind),
                    r.StartedAt, r.CompletedAt, r.Success,
                    [
                        .. r.Findings.Select(ReadFinding)
                    ],
                    r.LastObservedCommentAt, r.Pipeline, ReadObservations(r.FindingObservationsJson)))
        ];
    }

    public async Task<IReadOnlyList<ReviewRun>> GetStaleShellsAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        await using var db = CreateContext();
        // SQLite cannot translate DateTimeOffset inequality — filter null completion in SQL,
        // compare StartedAt in memory (the shell set is tiny).
        var runs = await db.Runs
            .Where(r => r.CompletedAt == null)
            .ToListAsync(ct);

        // Reaper input only — findings are not loaded; SaveRunAsync upsert preserves rows.
        return
        [
            .. runs
                .Where(r => r.StartedAt < olderThan)
                .Select(r => new ReviewRun(
                    r.Id, new PrKey(r.Org, r.Project, r.RepositoryId, r.PrId), r.HeadSha,
                    Enum.Parse<ReviewKind>(r.Kind), r.StartedAt, r.CompletedAt, r.Success,
                    [], r.LastObservedCommentAt, r.Pipeline, ReadObservations(r.FindingObservationsJson)))
        ];
    }

    private const string PrunableRunsCte =
        "WITH Prunable AS (" +
        "SELECT r.Id FROM Runs r " +
        "WHERE r.StartedAt < $olderThan " +
        // Recovery still needs the pinned run and its findings, even after ordinary history expires.
        "AND NOT EXISTS (SELECT 1 FROM Findings fi WHERE fi.RunId = r.Id AND (fi.PublicationIntentJson IS NOT NULL OR fi.PublicationAttempted = 1) AND fi.Published = 0 AND fi.PublicationRetiredReason IS NULL) " +
        "AND NOT EXISTS (SELECT 1 FROM SourcePublications sp WHERE sp.RunId = r.Id AND sp.Completed = 0) " +
        "AND NOT EXISTS (SELECT 1 FROM FixContinuations fc WHERE fc.RunId = r.Id AND fc.Completed = 0) " +
        "AND NOT EXISTS (SELECT 1 FROM QueuedRuns q WHERE q.RunId = r.Id COLLATE NOCASE) " +
        "AND NOT EXISTS (SELECT 1 FROM PushedFixes pf WHERE pf.RunId = r.Id AND pf.ReplyPosted = 0) " +
        "AND NOT EXISTS (SELECT 1 FROM ResolveActions ra WHERE ra.RunId = r.Id AND ra.ReplyPosted = 0) " +
        // Never the latest completed run of a PR — dedupe continuity depends on it.
        "AND r.Id NOT IN (" +
        "SELECT r2.Id FROM Runs r2 " +
        "WHERE r2.Org = r.Org AND r2.Project = r.Project AND r2.RepositoryId = r.RepositoryId AND r2.PrId = r.PrId " +
        "AND r2.CompletedAt IS NOT NULL AND r2.Success = 1 " +
        "ORDER BY r2.rowid DESC LIMIT 1) " +
        // Always keep at least the last minKeep runs of a PR regardless of age.
        "AND r.Id NOT IN (" +
        "SELECT r3.Id FROM Runs r3 " +
        "WHERE r3.Org = r.Org AND r3.Project = r.Project AND r3.RepositoryId = r.RepositoryId AND r3.PrId = r.PrId " +
        "ORDER BY r3.rowid DESC LIMIT $minKeep)) ";

    public async Task<int> PruneAsync(DateTimeOffset olderThan, int minRunsPerPr, CancellationToken ct)
    {
        await using var db = CreateContext();
        var connection = (SqliteConnection) db.Database.GetDbConnection();
        await connection.OpenAsync(ct).ConfigureAwait(false);
        try
        {
            // Immediate transaction serializes the check-and-delete across concurrent pruners,
            // mirroring the guarded ALTER pattern in the schema initializer.
            await using var tx = connection.BeginTransaction(deferred: false);
            await using (var deleteFindings = connection.CreateCommand())
            {
                deleteFindings.Transaction = tx;
                deleteFindings.CommandText = PrunableRunsCte + "DELETE FROM Findings WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deleteFindings, olderThan, minRunsPerPr);
                await deleteFindings.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deletePushedFixes = connection.CreateCommand())
            {
                deletePushedFixes.Transaction = tx;
                deletePushedFixes.CommandText = PrunableRunsCte + "DELETE FROM PushedFixes WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deletePushedFixes, olderThan, minRunsPerPr);
                await deletePushedFixes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteResolveActions = connection.CreateCommand())
            {
                deleteResolveActions.Transaction = tx;
                deleteResolveActions.CommandText =
                    PrunableRunsCte + "DELETE FROM ResolveActions WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deleteResolveActions, olderThan, minRunsPerPr);
                await deleteResolveActions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }


            await using (var deleteDecisions = connection.CreateCommand())
            {
                deleteDecisions.Transaction = tx;
                deleteDecisions.CommandText = PrunableRunsCte + "DELETE FROM FindingDecisions WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deleteDecisions, olderThan, minRunsPerPr);
                await deleteDecisions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteContinuations = connection.CreateCommand())
            {
                deleteContinuations.Transaction = tx;
                deleteContinuations.CommandText = PrunableRunsCte + "DELETE FROM FixContinuations WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deleteContinuations, olderThan, minRunsPerPr);
                await deleteContinuations.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var deleteSources = connection.CreateCommand())
            {
                deleteSources.Transaction = tx;
                deleteSources.CommandText = PrunableRunsCte + "DELETE FROM SourcePublications WHERE RunId IN (SELECT Id FROM Prunable)";
                AddPruneParameters(deleteSources, olderThan, minRunsPerPr);
                await deleteSources.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var pruned = 0;
            await using (var deleteRuns = connection.CreateCommand())
            {
                deleteRuns.Transaction = tx;
                deleteRuns.CommandText = PrunableRunsCte + "DELETE FROM Runs WHERE Id IN (SELECT Id FROM Prunable) RETURNING Id";
                AddPruneParameters(deleteRuns, olderThan, minRunsPerPr);
                await using var reader = await deleteRuns.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    pruned++;
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return pruned;
        }
        finally
        {
            await connection.CloseAsync().ConfigureAwait(false);
        }
    }

    private static void AddPruneParameters(SqliteCommand command, DateTimeOffset olderThan, int minRunsPerPr)
    {
        command.Parameters.Add(new SqliteParameter("$olderThan", olderThan));
        command.Parameters.Add(new SqliteParameter("$minKeep", minRunsPerPr));
    }

    private FindingStoreDbContext CreateContext() => new(_Options);
}
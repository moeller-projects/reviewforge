using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ReviewForge.Core.Domain;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    public async Task<SourcePublicationEnvelope?> GetSourcePublicationAsync(Guid runId, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var envelope = await ReadSourcePublicationAsync(db, runId, ct).ConfigureAwait(false);
        return envelope;
    }

    public async Task<IReadOnlyList<SourcePublicationEnvelope>> GetPendingSourcePublicationsAsync(PrKey pr, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var ids = new List<Guid>();
        await using (var command = RawCommand(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            "SELECT s.RunId FROM SourcePublications s JOIN Runs r ON r.Id=s.RunId COLLATE NOCASE WHERE s.Completed=0 AND r.Org=$org AND r.Project=$project AND r.RepositoryId=$repo AND r.PrId=$pr",
            ("$org", pr.Org), ("$project", pr.Project), ("$repo", pr.RepositoryId), ("$pr", pr.PrId)))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) ids.Add(Guid.Parse(reader.GetString(0)));
        var result = new List<SourcePublicationEnvelope>();
        foreach (var id in ids) result.Add((await ReadSourcePublicationAsync(db, id, ct).ConfigureAwait(false))!);
        return result;
    }

    public async Task<SourcePublicationEnvelope> SaveSourcePublicationDataAsync(ReviewRun run, SourcePublicationEnvelope envelope, CancellationToken ct)
    {
        envelope.ValidateStoredRun(run);
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var existing = await ReadRunAsync(db, run.Id, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Missing trusted source shell.");
        if (existing.Pr != run.Pr || existing.HeadSha != run.HeadSha || existing.StartedAt != run.StartedAt
            || existing.Pipeline != run.Pipeline || existing.CompletedAt is not null || existing.Success
            || existing.FindingObservations is not null && await ReadSourcePublicationAsync(db, run.Id, ct).ConfigureAwait(false) is null)
            throw new InvalidOperationException("Cannot adopt unknown source DATA.");
        await SaveRunAsync(db, run, ct).ConfigureAwait(false);
        var result = await CreateSourcePublicationAsync(db, envelope, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task<SourcePublicationEnvelope> CreateSourcePublicationAsync(SourcePublicationEnvelope envelope, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var result = await CreateSourcePublicationAsync(db, envelope, ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return result;
    }

    private static async Task<SourcePublicationEnvelope> CreateSourcePublicationAsync(FindingStoreDbContext db, SourcePublicationEnvelope envelope, CancellationToken ct)
    {
        envelope.Validate();
        envelope = envelope.Copy();
        if (envelope.Revision != 0
            || JsonSerializer.Serialize(envelope.Progress) != JsonSerializer.Serialize(envelope.Initial().Progress))
            throw new ArgumentException("Source publication must start at its initial revision.");
        if (await ReadSourcePublicationAsync(db, envelope.RunId, ct).ConfigureAwait(false) is { } existing)
        {
            if (!existing.SameSnapshot(envelope)) throw new InvalidOperationException("Source publication snapshot is immutable.");
            return existing;
        }
        var run = await ReadRunAsync(db, envelope.RunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Source publication run is missing.");
        envelope.ValidateStoredRun(run);
        if (run.CompletedAt is not null || run.Success
            || (await ReadFixContinuationAsync(db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(), envelope.RunId, ct).ConfigureAwait(false))?.Selection.SourceReview is not null)
            throw new InvalidOperationException("Cannot backfill source publication authority onto completed or legacy source work.");
        await ValidateSourceBindingsAsync(db, envelope, run, ct).ConfigureAwait(false);
        await using var insert = RawCommand(db.Database.GetDbConnection(), db.Database.CurrentTransaction!.GetDbTransaction(),
            "INSERT INTO SourcePublications (RunId,EnvelopeJson,Revision,Completed) VALUES ($run,$json,0,0)",
            ("$run", envelope.RunId.ToString("D")), ("$json", JsonSerializer.Serialize(envelope, ObservationJsonOptions)));
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return envelope;
    }

    private static async Task ValidateSourceBindingsAsync(FindingStoreDbContext db, SourcePublicationEnvelope envelope, ReviewRun run, CancellationToken ct)
    {
        foreach (var binding in envelope.FindingBindings)
        {
            var row = run.Findings.Single(f => f.DedupeKey == binding.Intent.DedupeKey);
            if (row.PublicationAttempted || row.Published || row.PublicationRetiredReason is not null
                || run.FindingObservations!.Any(o => o.DedupeKey == binding.Intent.DedupeKey && (o.PublicationAttempted || o.NewlyPosted))
                || row.PublicationIntent is { } original && original != binding.Intent)
                throw new InvalidOperationException("Cannot replace existing source finding operations.");
            await using var decision = RawCommand(db.Database.GetDbConnection(),
                db.Database.CurrentTransaction!.GetDbTransaction(), "SELECT Version,Origin,Actor,State,HeadSha FROM FindingDecisions WHERE RunId=$run AND FindingId=$finding ORDER BY Version DESC LIMIT 1",
                ("$run", envelope.RunId), ("$finding", binding.Intent.FindingId));
            await using var reader = await decision.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.GetInt64(0) != binding.DecisionVersion
                || reader.GetString(1) != binding.DecisionOrigin.ToString() || reader.GetString(2) != binding.DecisionActor
                || reader.GetString(3) != nameof(FindingDecisionState.Approved) || reader.GetString(4) != run.HeadSha)
                throw new InvalidOperationException("Source publication decision binding changed.");
        }
    }

    public async Task<SourcePublicationEnvelope> AdvanceSourcePublicationAsync(Guid runId, long expectedRevision,
        SourcePublicationProgress progress, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var current = await ReadSourcePublicationAsync(db, runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Source publication envelope is missing.");
        var advanced = current.Advance(expectedRevision, progress);
        var run = (await ReadRunAsync(db, runId, ct).ConfigureAwait(false))!;
        if (!current.PlanFrozen && advanced.PlanFrozen)
            await ValidateSourceBindingsAsync(db, advanced, run, ct).ConfigureAwait(false);
        if (advanced.Progress.SourceReviewPersisted && run.CompletedAt is null)
            throw new InvalidOperationException("Source review has not reached durable completion.");
        if (advanced.IsComplete)
        {
            if (advanced.FindingBindings.Any(b => !run.Findings.Any(f => f.DedupeKey == b.Intent.DedupeKey
                && f.PublicationIntent == b.Intent && (f.Published || f.PublicationRetiredReason is not null))))
                throw new InvalidOperationException("Source finding output is pending.");
        }
        await using var update = RawCommand(db.Database.GetDbConnection(), transaction.GetDbTransaction(),
            "UPDATE SourcePublications SET EnvelopeJson=$json,Revision=$revision,Completed=$completed WHERE RunId=$run AND Revision=$expected",
            ("$run", runId.ToString("D")), ("$json", JsonSerializer.Serialize(advanced, ObservationJsonOptions)),
            ("$revision", advanced.Revision), ("$completed", advanced.IsComplete ? 1 : 0), ("$expected", expectedRevision));
        if (await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            throw new InvalidOperationException("Source publication revision conflict.");
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return advanced;
    }

    private static async Task<SourcePublicationEnvelope?> ReadSourcePublicationAsync(FindingStoreDbContext db, Guid runId, CancellationToken ct)
    {
        SourcePublicationEnvelope envelope;
        await using (var command = RawCommand(db.Database.GetDbConnection(), db.Database.CurrentTransaction?.GetDbTransaction(),
            "SELECT EnvelopeJson,Revision,Completed FROM SourcePublications WHERE RunId=$run", ("$run", runId.ToString("D"))))
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return null;
            envelope = JsonSerializer.Deserialize<SourcePublicationEnvelope>(reader.GetString(0), ObservationJsonOptions)
                ?? throw new InvalidOperationException("Missing source publication payload.");
            envelope.Validate();
            if (envelope.RunId != runId || envelope.Revision != reader.GetInt64(1) || envelope.IsComplete != reader.GetBoolean(2))
                throw new InvalidOperationException("Inconsistent source publication identity, revision or completion.");
        }
        envelope.ValidateStoredRun(await ReadRunAsync(db, runId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Source publication run is missing."));
        return envelope;
    }
}

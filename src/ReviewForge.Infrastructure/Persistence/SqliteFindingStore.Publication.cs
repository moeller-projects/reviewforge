using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    private static FindingPublicationIntent? ReadPublicationIntent(string? json)
    {
        if (json is null) return null;
        var intent = JsonSerializer.Deserialize<FindingPublicationIntent>(json, ObservationJsonOptions)
            ?? throw new InvalidOperationException("Invalid publication intent.");
        intent.Validate();
        return intent;
    }

    public async Task RetireFindingPublicationAsync(Guid runId, FindingPublicationIntent intent, string reason, CancellationToken ct)
    {
        FindingPublicationRetirement.ValidateReason(reason);
        intent.Validate();
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.Include(r => r.Findings).SingleAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        var row = run.Findings.Single(f => f.DedupeKey == intent.DedupeKey);
        if (run.HeadSha != intent.HeadSha || ReadPublicationIntent(row.PublicationIntentJson) != intent
            || row.Published || row.PublicationAttempted
            || ReadObservations(run.FindingObservationsJson)?.Any(o => o.DedupeKey == intent.DedupeKey && o.PublicationAttempted) == true
            || row.PublicationRetiredReason is { } previous && previous != reason)
            throw new InvalidOperationException("Publication retirement conflicts with durable state.");
        row.PublicationRetiredReason = reason;
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<FindingPublicationIntent> CreateFindingPublicationIntentAsync(Guid runId, FindingPublicationIntent intent, CancellationToken ct)
    {
        intent.Validate();
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.Include(r => r.Findings).SingleAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        var row = run.Findings.Single(f => f.DedupeKey == intent.DedupeKey);
        (await ReadSourcePublicationAsync(db, runId, ct).ConfigureAwait(false))?.ValidateFindingIntent(intent);
        if (ReadPublicationIntent(row.PublicationIntentJson) is { } existing) return existing;
        if (run.HeadSha != intent.HeadSha || row.Published || row.PublicationAttempted)
            throw new InvalidOperationException("Cannot replace historical publication state.");
        row.PublicationIntentJson = JsonSerializer.Serialize(intent, ObservationJsonOptions);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return intent;
    }
}

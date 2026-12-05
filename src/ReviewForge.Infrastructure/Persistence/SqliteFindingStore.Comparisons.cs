using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using ReviewForge.Core.Domain;

namespace ReviewForge.Infrastructure.Persistence;

public sealed partial class SqliteFindingStore
{
    public async Task SaveFindingComparisonsAsync(Guid runId, string headSha,
        IReadOnlyDictionary<string, FindingComparison> comparisons, CancellationToken ct)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var run = await db.Runs.Include(r => r.Findings).SingleOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
        if (run is null || run.HeadSha != headSha || comparisons.Any(p => p.Value.HeadSha != headSha ||
            !run.Findings.Any(f => f.DedupeKey == p.Key && f.FindingJson is not null)))
            throw new ArgumentException("Comparison run, head or finding key does not match stored findings.");
        foreach (var row in run.Findings.Where(f => comparisons.ContainsKey(f.DedupeKey)))
        {
            var payload = JsonNode.Parse(row.FindingJson!) as JsonObject
                ?? throw new ArgumentException("Invalid stored finding payload.");
            payload["comparison"] = JsonSerializer.SerializeToNode(comparisons[row.DedupeKey], ObservationJsonOptions);
            row.FindingJson = payload.ToJsonString(ObservationJsonOptions);
        }
        if (ReadObservations(run.FindingObservationsJson) is { } observations)
            run.FindingObservationsJson = JsonSerializer.Serialize(observations.Select(o =>
                o.DedupeKey is { } key && comparisons.TryGetValue(key, out var comparison)
                    ? o with { Comparison = comparison } : o).ToArray(), ObservationJsonOptions);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
    }
}

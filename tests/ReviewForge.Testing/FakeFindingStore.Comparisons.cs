using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewForge.Core.Domain;

namespace ReviewForge.Testing;

public partial class FakeFindingStore
{
    public Exception? ThrowOnComparisonSave { get; set; }
    public Action? AfterFindingComparisonsSave { get; set; }

    public Task SaveFindingComparisonsAsync(Guid runId, string headSha,
        IReadOnlyDictionary<string, FindingComparison> comparisons, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if ((ThrowOnComparisonSave ?? ThrowOnSave) is { } error) return Task.FromException(error);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        lock (Runs)
        {
            var run = Runs.SingleOrDefault(r => r.Id == runId);
            if (run is null || run.HeadSha != headSha || comparisons.Any(p => p.Value.HeadSha != headSha ||
                !run.Findings.Any(f => f.DedupeKey == p.Key && f.FindingJson is not null)))
                throw new ArgumentException("Comparison run, head or finding key does not match stored findings.");
            // Prepare every payload before applying any write, matching the SQLite transaction.
            var payloads = run.Findings.Where(f => comparisons.ContainsKey(f.DedupeKey)).ToDictionary(f => f.DedupeKey, f =>
            {
                var payload = JsonNode.Parse(f.FindingJson!) as JsonObject
                    ?? throw new ArgumentException("Invalid stored finding payload.");
                payload["comparison"] = JsonSerializer.SerializeToNode(comparisons[f.DedupeKey], json);
                return payload.ToJsonString(json);
            }, StringComparer.Ordinal);
            foreach (var records in new[] { Runs, RecentRuns })
            {
                var index = records.FindIndex(r => r.Id == runId);
                if (index < 0) continue;
                var current = records[index];
                records[index] = current with
                {
                    Findings = current.Findings.Select(f => payloads.TryGetValue(f.DedupeKey, out var payload)
                        ? f with { FindingJson = payload } : f).ToArray(),
                    FindingObservations = current.FindingObservations?.Select(o =>
                        o.DedupeKey is { } key && comparisons.TryGetValue(key, out var comparison)
                            ? o with { Comparison = comparison } : o).ToArray(),
                };
            }
        }
        AfterFindingComparisonsSave?.Invoke();
        return Task.CompletedTask;
    }
}

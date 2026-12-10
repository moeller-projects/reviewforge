using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;

namespace ReviewForge.Core.AutoFix;

/// <summary>
/// Builds the finding rows persisted by begin-run/persist-run: accepted findings (with
/// their full payload and applied-fix JSON), and carried-forward prior findings. Historical
/// command audit keys use "thread-{id}" and are excluded from carry-forward.
/// </summary>
internal static class AppliedFixPersistence
{
    private static readonly JsonSerializerOptions JsonOptions = new() {WriteIndented = false};
    private static readonly JsonSerializerOptions FindingJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Accepted finding payloads + carry-forward, with deterministic-fix audit JSON attached.</summary>
    public static List<StoredFinding> BuildRows(
        ReviewContext ctx, Func<string, int?>? threadIdResolver = null)
    {
        var fixJsonByKey = ctx.AutoFix.AppliedFixes
            .Where(a => a.Proposal.SourceThreadId is null)
            .ToDictionary(a => a.DedupeKey, a => JsonSerializer.Serialize(a, JsonOptions), StringComparer.Ordinal);

        var acceptedKeys = ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey!).ToHashSet(StringComparer.Ordinal);
        // Keep duplicate evidence in observations, not permanent known-key history.
        return ctx.Validation.AcceptedFindings.Where(f => !f.IsDuplicate)
            .Select(f => new StoredFinding(
                f.DedupeKey!, f.RuleId, f.Severity, f.Title,
                f.Anchor?.FilePath, f.Anchor?.StartLine,
                threadIdResolver?.Invoke(f.DedupeKey!),
                f.DedupeKey is not null && fixJsonByKey.TryGetValue(f.DedupeKey, out var json) ? json : null,
                FindingJson: JsonSerializer.Serialize(f, FindingJsonOptions)))
            // Carry-forward from P0-1: prior keys remain known identities. Commanded-fix
            // audit rows ("thread-") are NOT identities — they must never re-enter the
            // known-key set or the carry-forward chain.
            .Concat((ctx.Fetch.PriorRun?.Findings ?? [])
                .Where(p => !acceptedKeys.Contains(p.DedupeKey)
                            && !p.DedupeKey.StartsWith(AppliedFix.CommandKeyPrefix, StringComparison.Ordinal))
                .Select(p => p with {AppliedFixJson = null}))
            .ToList();
    }
}

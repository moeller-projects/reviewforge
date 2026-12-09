using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Commits;

/// <summary>Shared canonical intent, guarded CAS push and positive-only ancestry recovery.
/// Callers persist their complete reply intent before calling PushAsync. Rejection bookkeeping
/// belongs to the caller; an arbitrary exception never deletes or terminalizes canonical intent.</summary>
public sealed class GuardedPush(IGitOps git, IFindingStore store, string? pat = null)
{
    public static bool IsManaged(PushedFix fix) => fix.DedupeKey.StartsWith("checkpoint:", StringComparison.Ordinal)
        || fix.DedupeKey.StartsWith("resolve:", StringComparison.Ordinal);

    public async Task SaveIntentAsync(PrKey pr, Guid runId, IReadOnlyList<PushedFix> rows,
        Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        if (rows.Count == 0 || rows.Any(row => row.RunId != runId || string.IsNullOrWhiteSpace(row.CommitSha)))
            throw new InvalidOperationException("Empty or mismatched push intent.");
        var existing = await store.GetPushedFixesAsync(pr, runId, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (existing.Count != 0) throw new InvalidOperationException("Run already has canonical push intent; recover it, never repush.");
        await store.SavePushedFixesAsync(pr, runId, rows, ct).ConfigureAwait(false);
        Check(guard, ct);
    }

    public async Task PushAsync(PrKey pr, Guid runId, string repo, string cloneUrl, string branch,
        string expectedHead, Func<bool> guard, CancellationToken ct, string? expectedLocalHead = null)
    {
        Check(guard, ct);
        var rows = await store.GetPushedFixesAsync(pr, runId, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (rows.Count == 0 || rows.Any(row => row.Pushed)) throw new InvalidOperationException("Missing or already confirmed intent.");
        var tip = await git.GetRemoteTipAsync(repo, cloneUrl, branch, pat, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (!string.Equals(tip, expectedHead, StringComparison.OrdinalIgnoreCase))
            throw new PrHeadChangedException(expectedHead, tip ?? "<missing>");
        if (expectedLocalHead is not null)
        {
            var local = await git.GetHeadShaAsync(repo, ct).ConfigureAwait(false);
            Check(guard, ct);
            if (!string.Equals(local, expectedLocalHead, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Local HEAD drifted before push.");
        }
        Check(guard, ct);
        await git.PushAsync(repo, cloneUrl, branch, expectedHead, pat, ct).ConfigureAwait(false);
        // Confirmation must survive caller cancellation after an accepted external mutation.
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.ConfirmPushedFixesAsync(pr, runId, audit.Token).ConfigureAwait(false);
    }

    public async Task<bool> ConfirmReachableAsync(PrKey pr, Guid runId, string repo, string cloneUrl,
        string branch, Func<bool> guard, CancellationToken ct)
    {
        Check(guard, ct);
        var rows = await store.GetPushedFixesAsync(pr, runId, ct).ConfigureAwait(false);
        Check(guard, ct);
        if (rows.Count == 0) return false;
        if (rows.All(row => row.Pushed)) return true;
        var reachable = await git.GetCommitsOnRemoteBranchAsync(repo, cloneUrl, branch,
            rows.Select(row => row.CommitSha).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), pat, ct).ConfigureAwait(false);
        Check(guard, ct);
        // Later remote movement and missing ancestry cannot prove that the original push failed.
        if (!rows.All(row => reachable.Contains(row.CommitSha))) return false;
        using var audit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await store.ConfirmPushedFixesAsync(pr, runId, audit.Token).ConfigureAwait(false);
        return true;
    }

    public static void Check(Func<bool> guard, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!guard()) throw new InvalidOperationException("Original worker claim/queue lease lost.");
    }
}

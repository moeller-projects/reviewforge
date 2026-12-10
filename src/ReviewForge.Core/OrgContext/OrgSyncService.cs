using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Workspaces;

namespace ReviewForge.Core.OrgContext;

/// <summary>Refreshes search-only trees; shared bare mirrors are never removed.</summary>
public sealed class OrgSyncService : IDisposable
{
    private readonly IRepositoryCatalog _Catalog;
    private readonly IGitOps _Git;
    private readonly IWorkspaceFs _Fs;
    private readonly OrgManifestStore _Store;
    private readonly string _Root;
    private readonly string? _Pat;
    private readonly OrgContextPolicy _Policy;
    private readonly ILogger<OrgSyncService>? _Logger;
    private readonly SemaphoreSlim _Sweep = new(1, 1);
    private readonly ObservableGauge<int> _Gauge;
    private OrgManifest _Latest = OrgManifest.Empty;

    public OrgSyncService(IRepositoryCatalog catalog, IGitOps git, IWorkspaceFs fs, OrgManifestStore store,
        string workspaceRoot, string? pat, OrgContextPolicy policy, ILogger<OrgSyncService>? logger = null)
    {
        _Catalog = catalog; _Git = git; _Fs = fs; _Store = store; _Root = workspaceRoot; _Pat = pat; _Policy = policy; _Logger = logger;
        _Gauge = ReviewForgeTelemetry.Meter.CreateObservableGauge("reviewforge.org.repos", ObserveRepos);
    }

    private IEnumerable<Measurement<int>> ObserveRepos()
        => Volatile.Read(ref _Latest).Entries.GroupBy(e => e.State).Select(g => new Measurement<int>(g.Count(), new KeyValuePair<string, object?>("state", g.Key.ToString().ToLowerInvariant())));

    public async Task SyncAsync(CancellationToken ct)
    {
        await _Sweep.WaitAsync(ct);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var manifest = await _Store.LoadAsync(ct);
            Volatile.Write(ref _Latest, manifest);
            var catalog = await _Catalog.ListRepositoriesAsync(ct);
            foreach (var warning in catalog.Warnings) _Logger?.LogWarning("Organization catalog incomplete: {Warning}", warning);
            var plan = OrgSyncPlanner.Plan(catalog, manifest, _Policy);
            var entries = new ConcurrentDictionary<string, OrgManifestEntry>(manifest.Entries.ToDictionary(e => e.RepositoryId), StringComparer.OrdinalIgnoreCase);
            using var checkpoint = new SemaphoreSlim(1, 1);
            async Task SaveAsync(CancellationToken token)
            {
                await checkpoint.WaitAsync(token);
                try
                {
                    manifest = await _Store.SaveAsync(manifest with { Entries = entries.Values.OrderBy(e => e.RepositoryId, StringComparer.Ordinal).ToArray() }, token);
                    Volatile.Write(ref _Latest, manifest);
                }
                finally { checkpoint.Release(); }
            }
            try
            {
                await Parallel.ForEachAsync(plan.Actions, new ParallelOptions { MaxDegreeOfParallelism = _Policy.SyncConcurrency, CancellationToken = ct }, async (action, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    entries.TryGetValue(action.RepositoryId, out var previous);
                    try
                    {
                        var tree = OrgRepositoryPaths.TreePath(_Root, action.RepositoryId);
                        if (action.Kind == OrgSyncActionKind.Remove)
                        {
                            if (_Fs.DirectoryExists(tree)) _Fs.DeleteDirectory(tree, recursive: true);
                            entries.TryRemove(action.RepositoryId, out _);
                            if (action.Repository is { } excluded) entries[action.RepositoryId] = Entry(excluded, null, null, OrgSyncState.Skipped, action.Reason);
                        }
                        else if (action.Kind == OrgSyncActionKind.Skip)
                            entries[action.RepositoryId] = Entry(action.Repository!, null, null, OrgSyncState.Skipped, action.Reason);
                        else
                        {
                            var repo = action.Repository!;
                            var mirror = Path.Combine(_Root, "mirror", RepoCheckoutPool.KeyComponent(repo.RepositoryId));
                            var tip = await _Git.GetRemoteTipAsync(mirror, repo.CloneUrl, repo.DefaultBranch!, _Pat, token)
                                ?? throw new InvalidOperationException("Default branch is missing.");
                            if (tip != previous?.HeadSha || !_Fs.DirectoryExists(tree))
                            {
                                await _Git.WarmupMirrorAsync(mirror, repo.CloneUrl, tip, tip, _Pat, token);
                                _Fs.CreateDirectory(Path.GetDirectoryName(tree)!);
                                await _Git.CloneOrOpenAsync(repo.CloneUrl, tree, _Pat, token, mirror);
                                await _Git.EnsureCommitsAsync(tree, repo.CloneUrl, tip, tip, _Pat, token);
                                await _Git.CheckoutAsync(tree, tip, token);
                            }
                            entries[action.RepositoryId] = Entry(repo, tip, DateTimeOffset.UtcNow, OrgSyncState.Synced, null);
                        }
                        OrgContextTelemetry.SyncRepos.Add(1, new("action", action.Kind.ToString().ToLowerInvariant()), new("outcome", "ok"));
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        // Failure text is not persisted: transport exceptions may contain credentials.
                        entries[action.RepositoryId] = action.Kind == OrgSyncActionKind.Remove && previous is not null
                            ? previous with { HeadSha = null, State = OrgSyncState.Skipped, Reason = "remove-failed" }
                            : previous is { HeadSha: not null }
                            ? previous with { State = OrgSyncState.Stale, Reason = ex.GetType().Name }
                            : action.Repository is { } repo ? Entry(repo, null, null, OrgSyncState.Failed, ex.GetType().Name)
                            : previous! with { State = OrgSyncState.Failed, Reason = ex.GetType().Name };
                        _Logger?.LogWarning("Organization sync failed for repository {RepositoryId}: {FailureType}", action.RepositoryId, ex.GetType().Name);
                        OrgContextTelemetry.SyncRepos.Add(1, new("action", action.Kind.ToString().ToLowerInvariant()), new("outcome", "error"));
                    }
                    // N=1: checkpoint each completed repository, serialized across concurrent workers.
                    await SaveAsync(token);
                });
            }
            finally { await SaveAsync(CancellationToken.None); }
        }
        finally
        {
            OrgContextTelemetry.SyncDuration.Record(Stopwatch.GetElapsedTime(started).TotalSeconds);
            _Sweep.Release();
        }
    }

    private static OrgManifestEntry Entry(RepositoryInfo repo, string? sha, DateTimeOffset? at, OrgSyncState state, string? reason)
        => new(repo.RepositoryId, repo.ProjectName, repo.Name, repo.DefaultBranch ?? string.Empty, sha, at, state, reason);

    public void Dispose() => _Sweep.Dispose();
}

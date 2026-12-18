using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Ports;

namespace ReviewForge.Core.Workspaces;

/// <summary>Background-maintained default-branch snapshots. No disk budget or age eviction applies.
/// Directory lifecycle IO uses IWorkspaceFs; Git work uses IGitOps. Failed updates never mutate
/// the last readable snapshot. Partial inventories are not evidence of access revocation.</summary>
public sealed class ExternalRepositoryCache(
    IOrganizationRepositorySource source, IGitOps git, IWorkspaceFs fs, string root,
    string? pat = null, TimeProvider? clock = null, ILogger<ExternalRepositoryCache>? logger = null) : IExternalRepositoryCache
{
    private readonly object _Gate = new();
    private readonly SemaphoreSlim _Refresh = new(1, 1);
    private readonly Dictionary<string, Entry> _Entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Snapshot> _Snapshots = [];
    private readonly TimeProvider _Clock = clock ?? TimeProvider.System;
    private readonly string _Root = Path.GetFullPath(root);

    public IReadOnlyList<ExternalRepositoryInfo> List(string organization, string excludedRepositoryId, string? excludedProject = null)
    {
        lock (_Gate)
            return _Entries.Values.Select(e => e.Info)
                .Where(i => Same(i.Organization, organization) && !Excluded(i, excludedRepositoryId, excludedProject))
                .OrderBy(i => i.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public IExternalRepositoryLease? Acquire(string organization, string excludedRepositoryId, string repositoryId, string? excludedProject = null)
    {
        if (SameId(excludedRepositoryId, repositoryId)) return null;
        lock (_Gate)
        {
            if (!_Entries.TryGetValue(Key(organization, repositoryId), out var entry)
                || Excluded(entry.Info, excludedRepositoryId, excludedProject) || entry.Snapshot is not { } snapshot)
                return null;
            snapshot.Readers++;
            return new ExternalRepositoryLease(snapshot.Root, entry.Info, () => Release(snapshot));
        }
    }

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _Refresh.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            OrganizationRepositoryInventory inventory;
            try { inventory = await source.GetRepositoriesAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                lock (_Gate)
                    foreach (var entry in _Entries.Values) MarkFailed(entry, "Repository inventory refresh failed.");
                Warn("inventory", error);
                return;
            }

            var seen = inventory.Repositories.Select(r => Key(r.Organization, r.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            lock (_Gate)
            {
                foreach (var key in _Entries.Keys.Where(k => !seen.Contains(k)).ToArray())
                {
                    var entry = _Entries[key];
                    if (inventory.AccessDenied || Contains(inventory.DeniedProjects, entry.Info.Project, entry.Info.ProjectId))
                        MakeUnavailable(entry, "Repository access denied.");
                    else if (inventory.IsComplete || Contains(inventory.AuthoritativeProjects, entry.Info.Project, entry.Info.ProjectId))
                    {
                        Retire(entry.Snapshot);
                        _Entries.Remove(key);
                    }
                    else MarkFailed(entry, "Repository inventory is incomplete; access could not be rechecked.");
                }
                foreach (var repo in inventory.Repositories)
                {
                    var key = Key(repo.Organization, repo.Id);
                    if (!_Entries.ContainsKey(key))
                        _Entries[key] = new(new(repo.Organization, repo.Project, repo.Id, repo.Name,
                            repo.DefaultBranch, null, "syncing", null, null, null, repo.ProjectId));
                    var entry = _Entries[key];
                    entry.Info = entry.Info with { Name = repo.Name, Project = repo.Project, ProjectId = repo.ProjectId };
                    if (inventory.AccessDenied || Contains(inventory.DeniedProjects, repo.Project, repo.ProjectId))
                        MakeUnavailable(entry, "Repository access denied.");
                    else if (UnavailableReason(repo) is { } reason)
                        MakeUnavailable(entry, reason);
                    else if (repo.Error is not null)
                        MarkFailed(entry, "Repository default-branch head could not be checked.");
                    else if (entry.Snapshot is not null && !Same(entry.Info.CommitSha, repo.HeadSha))
                        MarkFailed(entry, "A newer default-branch head is synchronizing; this copy is stale.");
                }
            }

            foreach (var repo in inventory.Repositories)
            {
                ct.ThrowIfCancellationRequested();
                if (inventory.AccessDenied || Contains(inventory.DeniedProjects, repo.Project, repo.ProjectId)) continue;
                await SynchronizeAsync(repo, ct).ConfigureAwait(false);
            }
            CleanupOrphans();
        }
        finally { _Refresh.Release(); }
    }

    private async Task SynchronizeAsync(OrganizationRepository repo, CancellationToken ct)
    {
        Entry entry;
        lock (_Gate)
        {
            entry = _Entries[Key(repo.Organization, repo.Id)];
            // Readiness and failures are applied before any downloads, not in queue order.
            if (UnavailableReason(repo) is not null || repo.Error is not null) return;
            if (entry.Snapshot is not null && Same(entry.Info.CommitSha, repo.HeadSha))
            {
                entry.Info = entry.Info with { Name = repo.Name, Project = repo.Project, DefaultBranch = repo.DefaultBranch,
                    State = "ready", LastCheckedAt = _Clock.GetUtcNow(), Error = null, ProjectId = repo.ProjectId };
                return;
            }
        }

        var path = Path.Combine(_Root, "snapshots", Guid.NewGuid().ToString("N"));
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Key(repo.Organization, repo.Id).ToLowerInvariant())));
        try
        {
            fs.CreateDirectory(Path.GetDirectoryName(path)!);
            var checkout = await git.CloneOrOpenAsync(repo.CloneUrl, path, pat, ct,
                Path.Combine(_Root, "mirrors", identity)).ConfigureAwait(false);
            await git.EnsureCommitsAsync(checkout, repo.CloneUrl, repo.HeadSha!, repo.HeadSha!, pat, ct).ConfigureAwait(false);
            await git.CheckoutAsync(checkout, repo.HeadSha!, ct).ConfigureAwait(false);
            lock (_Gate)
            {
                var old = entry.Snapshot;
                entry.Snapshot = new(checkout);
                _Snapshots.Add(entry.Snapshot);
                entry.Info = new(repo.Organization, repo.Project, repo.Id, repo.Name, repo.DefaultBranch, repo.HeadSha,
                    "ready", _Clock.GetUtcNow(), _Clock.GetUtcNow(), null, repo.ProjectId);
                Retire(old);
            }
        }
        catch (OperationCanceledException)
        {
            Delete(path);
            throw;
        }
        catch (Exception error)
        {
            Delete(path);
            lock (_Gate) MarkFailed(entry, "Repository synchronization failed; the last successful copy, if any, is stale.");
            Warn("synchronization", error);
        }
    }

    private static bool Contains(IReadOnlySet<string>? projects, string project, string? projectId)
        => projects?.Any(p => Same(p, project) || (projectId is not null && SameId(p, projectId))) == true;

    private static string? UnavailableReason(OrganizationRepository repo)
        => repo.AccessDenied ? "Repository access denied."
            : repo.Error is null && (string.IsNullOrWhiteSpace(repo.DefaultBranch) || string.IsNullOrWhiteSpace(repo.HeadSha))
                ? "Repository has no readable default-branch head." : null;

    private void MakeUnavailable(Entry entry, string reason)
    {
        Retire(entry.Snapshot);
        entry.Snapshot = null;
        entry.Info = entry.Info with { State = "unavailable", CommitSha = null, Error = reason };
    }

    private static void MarkFailed(Entry entry, string error)
        => entry.Info = entry.Info with { State = entry.Snapshot is null ? "unavailable" : "stale", Error = error };

    private void Retire(Snapshot? snapshot)
    {
        if (snapshot is null) return;
        snapshot.Retired = true;
        if (snapshot.Readers == 0) _Snapshots.Remove(snapshot);
    }

    private void Release(Snapshot snapshot)
    {
        bool delete;
        lock (_Gate)
        {
            delete = --snapshot.Readers == 0 && snapshot.Retired;
            if (delete) _Snapshots.Remove(snapshot);
        }
        if (delete) Delete(snapshot.Root);
    }

    private void CleanupOrphans()
    {
        try
        {
            var directory = Path.Combine(_Root, "snapshots");
            if (!fs.DirectoryExists(directory)) return;
            HashSet<string> live;
            lock (_Gate) live = _Snapshots.Select(s => s.Root).ToHashSet(StringComparer.Ordinal);
            foreach (var path in fs.EnumerateDirectories(directory))
                if (!live.Contains(path)) Delete(path);
        }
        catch (Exception error) { Warn("orphan cleanup", error); }
    }

    private void Delete(string path)
    {
        try { if (fs.DirectoryExists(path)) fs.DeleteDirectory(path, true); }
        catch (Exception error) { Warn("cleanup", error); }
    }

    private void Warn(string operation, Exception error)
        => logger?.LogWarning("External repository {Operation} failed ({ErrorType}); no credential-bearing error details recorded.", operation, error.GetType().Name);

    private static bool Same(string? left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    private static bool SameId(string left, string right)
        => Same(left, right) || (Guid.TryParse(left, out var a) && Guid.TryParse(right, out var b) && a == b);
    private static bool Excluded(ExternalRepositoryInfo info, string id, string? project)
        => SameId(info.Id, id) || (project is not null && Same(info.Name, id)
            && (Same(info.Project, project) || (info.ProjectId is not null && SameId(info.ProjectId, project))));
    private static string Key(string organization, string id)
        => organization + "\0" + (Guid.TryParse(id, out var guid) ? guid.ToString("D") : id);
    private sealed class ExternalRepositoryLease(string root, ExternalRepositoryInfo info, Action release) : IExternalRepositoryLease
    {
        private Action? _Release = release;
        public string Root { get; } = root;
        public ExternalRepositoryInfo Info { get; } = info;
        public void Dispose() => Interlocked.Exchange(ref _Release, null)?.Invoke();
    }

    private sealed class Entry(ExternalRepositoryInfo info)
    {
        public ExternalRepositoryInfo Info = info;
        public Snapshot? Snapshot;
    }
    private sealed class Snapshot(string root)
    {
        public string Root { get; } = root;
        public int Readers;
        public bool Retired;
    }
}

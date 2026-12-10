using System.Collections.Concurrent;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Ado;

/// <summary>Covered paging and failure isolation over thin, retried SDK delegates.</summary>
public sealed class AdoRepositoryCatalogReader(
    string org,
    Func<string?, int, CancellationToken, Task<AdoProjectPage>> projects,
    Func<string, CancellationToken, Task<IReadOnlyList<GitRepository>>> repositories,
    Func<string, Guid, CancellationToken, Task<GitRepository>> repositoryDetails)
{
    public async Task<RepositoryCatalog> ReadAsync(CancellationToken ct)
    {
        var rows = new ConcurrentDictionary<(Guid Project, Guid Repository), RepositoryInfo>();
        var warnings = new ConcurrentDictionary<string, byte>();
        var seenProjects = new HashSet<Guid>();
        var seenTokens = new HashSet<string>();
        string? continuation = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            AdoProjectPage page;
            try
            {
                page = await projects(continuation, 100, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                warnings.TryAdd("Project catalog could not be fully retrieved.", 0);
                break;
            }

            var batch = new List<TeamProjectReference>();
            foreach (var project in page.Projects)
            {
                if (project.Id == Guid.Empty || string.IsNullOrWhiteSpace(project.Name))
                {
                    warnings.TryAdd("A project with missing identity was omitted.", 0);
                    continue;
                }
                if (seenProjects.Add(project.Id)) batch.Add(project);
            }
            await Parallel.ForEachAsync(batch,
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (project, token) =>
                {
                    var projectId = project.Id.ToString();
                    IReadOnlyList<GitRepository> repos;
                    try
                    {
                        repos = await repositories(projectId, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception)
                    {
                        warnings.TryAdd("Repositories from one or more projects could not be fully retrieved.", 0);
                        return;
                    }
                    foreach (var repository in repos)
                    {
                        token.ThrowIfCancellationRequested();
                        var key = (project.Id, repository.Id);
                        if (rows.ContainsKey(key)) continue;
                        try
                        {
                            var cloneUrl = repository.RemoteUrl;
                            if (repository.Id != Guid.Empty && string.IsNullOrWhiteSpace(cloneUrl))
                                cloneUrl = (await repositoryDetails(projectId, repository.Id, token).ConfigureAwait(false)).RemoteUrl;
                            // Preserve list metadata when the detail request only supplies the missing clone URL.
                            var row = AdoRepositoryMapper.Map(org, project, repository, cloneUrl);
                            rows.TryAdd(key, row);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception)
                        {
                            warnings.TryAdd("One or more repositories could not be mapped or have no clone URL.", 0);
                        }
                    }
                }).ConfigureAwait(false);

            continuation = page.ContinuationToken;
            if (string.IsNullOrEmpty(continuation)) break;
            if (!seenTokens.Add(continuation))
            {
                warnings.TryAdd("Project catalog returned a repeated continuation token.", 0);
                break;
            }
        }
        ct.ThrowIfCancellationRequested();
        return new([.. rows.Values.OrderBy(r => r.ProjectId, StringComparer.Ordinal)
            .ThenBy(r => r.RepositoryId, StringComparer.Ordinal)], warnings.IsEmpty,
            [.. warnings.Keys.Order(StringComparer.Ordinal)]);
    }
}

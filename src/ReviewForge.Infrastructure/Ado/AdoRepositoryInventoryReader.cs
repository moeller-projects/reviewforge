using System.Net;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.Security;
using Microsoft.VisualStudio.Services.WebApi;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Ado;

/// <summary>Organization repository inventory with opaque project paging and isolated failures.
/// Delegates are thin SDK calls; repository listing has no skip/top or continuation parameters.</summary>
public sealed class AdoRepositoryInventoryReader(
    string organization,
    Func<string?, int, CancellationToken, Task<AdoProjectPage>> projects,
    Func<string, CancellationToken, Task<IReadOnlyList<GitRepository>>> repositories,
    Func<string, Guid, string, CancellationToken, Task<IReadOnlyList<GitRef>>> refs)
{
    private const int PageSize = 100;
    private const string HeadError = "Repository default branch could not be retrieved.";

    public async Task<OrganizationRepositoryInventory> ReadAsync(CancellationToken ct)
    {
        var rows = new Dictionary<(string Project, Guid Id), OrganizationRepository>();
        var seenProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenTokens = new HashSet<string>(StringComparer.Ordinal);
        var complete = true;
        var accessDenied = false;
        var authoritativeProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var deniedProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? continuation = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            AdoProjectPage page;
            try
            {
                page = await projects(continuation, PageSize, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                accessDenied = IsAccessDenied(error);
                complete = false;
                break;
            }
            foreach (var project in page.Projects)
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(project.Name))
                {
                    complete = false;
                    continue;
                }
                if (!seenProjects.Add(project.Name)) continue;
                IReadOnlyList<GitRepository> listed;
                try
                {
                    listed = await repositories(project.Name, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    if (IsAccessDenied(error)) deniedProjects.Add(project.Id == Guid.Empty ? project.Name : project.Id.ToString());
                    complete = false;
                    continue;
                }
                var identitiesComplete = true;
                foreach (var repository in listed)
                {
                    ct.ThrowIfCancellationRequested();
                    if (repository.Id == Guid.Empty || string.IsNullOrWhiteSpace(repository.Name))
                    {
                        identitiesComplete = false;
                        complete = false;
                        continue;
                    }
                    var key = (project.Name, repository.Id);
                    if (rows.ContainsKey(key)) continue;
                    var branch = string.IsNullOrWhiteSpace(repository.DefaultBranch) ? null : repository.DefaultBranch;
                    var cloneUrl = SafeCloneUrl(repository.RemoteUrl);
                    var row = new OrganizationRepository(organization, project.Name, repository.Id.ToString(),
                        repository.Name, cloneUrl, branch, null,
                        Error: cloneUrl.Length == 0 ? "Repository clone URL could not be retrieved." : null,
                        ProjectId: project.Id.ToString());
                    if (branch is not null)
                    {
                        try
                        {
                            if (!branch.StartsWith("refs/heads/", StringComparison.Ordinal) || branch.Length == "refs/heads/".Length)
                                throw new InvalidOperationException(HeadError);
                            var matches = await refs(project.Name, repository.Id, branch["refs/".Length..], ct)
                                .ConfigureAwait(false);
                            // ADO's ref filter is a prefix query, not an exact branch lookup.
                            var head = matches.FirstOrDefault(r => string.Equals(r.Name, branch, StringComparison.Ordinal))?.ObjectId;
                            row = row with { HeadSha = string.IsNullOrWhiteSpace(head) || head.All(c => c == '0') ? null : head };
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            row = row with { AccessDenied = IsAccessDenied(ex), Error = HeadError };
                        }
                    }
                    rows.Add(key, row);
                }
                if (identitiesComplete) authoritativeProjects.Add(project.Id == Guid.Empty ? project.Name : project.Id.ToString());
            }
            continuation = page.ContinuationToken;
            if (string.IsNullOrEmpty(continuation)) break;
            if (!seenTokens.Add(continuation))
            {
                complete = false;
                break;
            }
        }
        ct.ThrowIfCancellationRequested();
        return new([.. rows.Values], complete, authoritativeProjects, deniedProjects, accessDenied);
    }

    private static bool IsAccessDenied(Exception ex) => ex switch
    {
        VssUnauthorizedException or AccessCheckException => true,
        VssServiceResponseException { HttpStatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => true,
        HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => true,
        _ => false
    };

    private static string SafeCloneUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps) return "";
        return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri.AbsoluteUri;
    }
}

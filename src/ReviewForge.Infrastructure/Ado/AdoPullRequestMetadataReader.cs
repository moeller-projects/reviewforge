using Microsoft.TeamFoundation.SourceControl.WebApi;
using ReviewForge.Core.Domain;

namespace ReviewForge.Infrastructure.Ado;

/// <summary>Covered lifecycle/identity mapping over one cheap host read, without clone or work-item enrichment.</summary>
public sealed class AdoPullRequestMetadataReader(string org, Uri organizationUrl,
    Func<PrKey, CancellationToken, Task<GitPullRequest>> read)
{
    private readonly Uri _BrowserBase = SafeBrowserBase(organizationUrl);

    public async Task<PullRequestMetadata?> ReadAsync(PrKey key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (key.PrId <= 0 || !string.Equals(key.Org, org, StringComparison.OrdinalIgnoreCase)) return null;
        var pr = await read(key, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var repo = pr.Repository;
        var project = repo?.ProjectReference;
        if (pr.PullRequestId != key.PrId || repo is null || repo.Id == Guid.Empty || project is null
            || (!string.Equals(repo.Id.ToString(), key.RepositoryId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(repo.Name, key.RepositoryId, StringComparison.OrdinalIgnoreCase))
            || (!string.Equals(project.Name, key.Project, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(project.Id.ToString(), key.Project, StringComparison.OrdinalIgnoreCase))) return null;
        var state = pr.Status switch
        {
            PullRequestStatus.Active => PullRequestState.Active,
            PullRequestStatus.Completed => PullRequestState.Completed,
            PullRequestStatus.Abandoned => PullRequestState.Abandoned,
            _ => PullRequestState.Unknown,
        };
        var browserUrl = new Uri(_BrowserBase.AbsoluteUri.TrimEnd('/') + "/" + Uri.EscapeDataString(key.Project)
            + "/_git/" + repo.Id + "/pullrequest/" + key.PrId).AbsoluteUri;
        return new(key, pr.Title, repo.Name, browserUrl, pr.LastMergeSourceCommit?.CommitId, state);
    }

    private static Uri SafeBrowserBase(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            throw new ArgumentException("Organization browser URL must use HTTP or HTTPS.", nameof(uri));
        return new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri;
    }
}

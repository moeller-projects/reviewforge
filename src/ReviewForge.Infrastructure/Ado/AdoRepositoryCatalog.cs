using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.WebApi;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Ado;

/// <summary>Thin read-only SDK transport; paging, mapping and partial results live in the covered reader.
/// Register as a singleton to share the connection's cached typed clients.</summary>
[ExcludeFromCodeCoverage]
public sealed class AdoRepositoryCatalog : IRepositoryCatalog
{
    private readonly VssConnection _Connection;
    private readonly TransientRetryPolicy _Retry;
    private readonly string _Org;

    public AdoRepositoryCatalog(AdoOptions options, ILogger<AdoRepositoryCatalog>? logger = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Pat))
            throw new InvalidOperationException(
                $"ADO PAT missing — set the {AdoOptions.PatEnvironmentVariable} environment variable.");
        var url = new Uri(options.OrgUrl);
        var path = url.AbsolutePath.Trim('/');
        _Org = path.Length == 0 ? url.Host : path.Split('/')[0];
        _Connection = new VssConnection(url, new VssBasicCredential(string.Empty, options.Pat));
        _Retry = new TransientRetryPolicy(options.Retry, AdoTransientErrors.IsTransient,
            AdoTransientErrors.ProbeRetryAfter, logger, clock);
    }

    public Task<RepositoryCatalog> ListRepositoriesAsync(CancellationToken ct)
        => new AdoRepositoryCatalogReader(_Org,
            async (continuation, top, token) => await _Retry.ExecuteAsync(async attemptCt =>
            {
                var client = await _Connection.GetClientAsync<ProjectHttpClient>(attemptCt).ConfigureAwait(false);
                // The SDK exposes no transport cancellation token on GetProjects; cancel the wait instead.
                var page = await client.GetProjects(top: top, continuationToken: continuation)
                    .WaitAsync(attemptCt).ConfigureAwait(false);
                return new AdoProjectPage(page.ToArray(), page.ContinuationToken);
            }, "GetCatalogProjects", token).ConfigureAwait(false),
            async (project, token) => await _Retry.ExecuteAsync(async attemptCt =>
            {
                var git = await _Connection.GetClientAsync<GitHttpClient>(attemptCt).ConfigureAwait(false);
                return await git.GetRepositoriesAsync(project, includeHidden: true, cancellationToken: attemptCt)
                    .ConfigureAwait(false);
            }, "GetCatalogRepositories", token).ConfigureAwait(false),
            async (project, repositoryId, token) => await _Retry.ExecuteAsync(async attemptCt =>
            {
                var git = await _Connection.GetClientAsync<GitHttpClient>(attemptCt).ConfigureAwait(false);
                return await git.GetRepositoryAsync(project, repositoryId, cancellationToken: attemptCt)
                    .ConfigureAwait(false);
            }, "GetCatalogRepository", token).ConfigureAwait(false)).ReadAsync(ct);
}

using Microsoft.TeamFoundation.Core.WebApi;
using Microsoft.TeamFoundation.SourceControl.WebApi;
using ReviewForge.Core.Ports;

namespace ReviewForge.Infrastructure.Ado;

/// <summary>Pure repository metadata mapping; disabled and empty repositories remain visible.</summary>
public static class AdoRepositoryMapper
{
    public static RepositoryInfo Map(string org, TeamProjectReference project, GitRepository repository, string? cloneUrl = null)
    {
        cloneUrl ??= repository.RemoteUrl;
        if (project.Id == Guid.Empty || string.IsNullOrWhiteSpace(project.Name)
            || repository.Id == Guid.Empty || string.IsNullOrWhiteSpace(repository.Name)
            || string.IsNullOrWhiteSpace(cloneUrl))
            throw new ArgumentException("Repository identity and clone URL are required.");

        return new(org, project.Id.ToString(), project.Name, repository.Id.ToString(), repository.Name,
            repository.DefaultBranch, cloneUrl, repository.Size, repository.IsDisabled == true);
    }
}

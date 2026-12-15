using Microsoft.Extensions.Options;
using ReviewForge.Infrastructure.Filesystem;

namespace ReviewForge.Service;

/// <summary>Validates the dedicated diagnostic destination before any worker starts.</summary>
public sealed class AgentTraceStartupTask(
    FileAgentTraceWriter writer, IOptions<WorkspaceOptions> workspace, IHostEnvironment environment,
    IOptions<AgentTraceOptions> options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var directory = options.Value.Directory!;
        var forbidden = new List<string> { workspace.Value.WorkDir, environment.ContentRootPath };
        if (environment is IWebHostEnvironment web && !string.IsNullOrWhiteSpace(web.WebRootPath))
            forbidden.Add(web.WebRootPath);
        foreach (var path in forbidden) RejectLinkedLocation(path, cancellationToken);
        foreach (var location in new[] { directory, environment.ContentRootPath })
        {
            for (var ancestor = new DirectoryInfo(Path.GetFullPath(location)); ancestor is not null; ancestor = ancestor.Parent)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (System.IO.Directory.Exists(Path.Combine(ancestor.FullName, ".git"))
                    || File.Exists(Path.Combine(ancestor.FullName, ".git")))
                    forbidden.Add(ancestor.FullName);
            }
        }
        if (forbidden.Any(path => Overlaps(directory, Path.GetFullPath(path))))
            throw new InvalidOperationException("AgentTrace:Directory must be separate from source, application, web, and workspace directories.");
        await writer.InitializeAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void RejectLinkedLocation(string path, CancellationToken cancellationToken)
    {
        // Fail closed on aliases: lexical separation alone cannot exclude their physical workspace/web targets.
        for (string? current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("AgentTrace requires unlinked workspace, application, and web-root paths.");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static bool Overlaps(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        left = Path.TrimEndingDirectorySeparator(Path.GetFullPath(left));
        right = Path.TrimEndingDirectorySeparator(Path.GetFullPath(right));
        return left.Equals(right, comparison) || left.StartsWith(WithSeparator(right), comparison) || right.StartsWith(WithSeparator(left), comparison);
    }

    private static string WithSeparator(string path) => Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

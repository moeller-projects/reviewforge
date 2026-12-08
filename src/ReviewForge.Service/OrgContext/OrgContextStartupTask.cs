using Microsoft.Extensions.Options;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Ports;

namespace ReviewForge.Service.OrgContext;

/// <summary>Validates the required search executable before organization sync can start.</summary>
public sealed class OrgContextStartupTask : IHostedService
{
    private readonly IProcessRunner _Runner;
    private readonly IWorkspaceFs _Fs;
    private readonly string _Root;
    private readonly OrgContextPolicy _Policy;

    public OrgContextStartupTask(IProcessRunner runner, IWorkspaceFs fs,
        IOptions<WorkspaceOptions> workspace, IOptions<OrgContextOptions> options)
        : this(runner, fs, workspace.Value.WorkDir, options.Value) { }

    public OrgContextStartupTask(IProcessRunner runner, IWorkspaceFs fs, string workspaceRoot, OrgContextPolicy policy)
    {
        _Runner = runner;
        _Fs = fs;
        _Root = workspaceRoot;
        _Policy = policy;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProcessRunResult result;
        try
        {
            result = await _Runner.RunAsync([_Policy.RipgrepPath, "--version"], null,
                TimeSpan.FromSeconds(_Policy.SearchTimeoutSeconds), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // Process errors can contain credential-bearing paths or environment values.
            throw new InvalidOperationException($"OrgContext requires ripgrep: executable check failed ({ex.GetType().Name}). Check OrgContext:RipgrepPath.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!result.Succeeded)
            throw new InvalidOperationException(result.TimedOut
                ? "OrgContext requires ripgrep: executable check timed out. Check OrgContext:RipgrepPath."
                : "OrgContext requires ripgrep: executable check returned a nonzero exit code. Check OrgContext:RipgrepPath.");

        _Fs.CreateDirectory(Path.Combine(_Root, "org"));
        _Fs.CreateDirectory(Path.Combine(_Root, "org", "trees"));
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

using ReviewForge.Core.Ports;

namespace ReviewForge.Testing;

public sealed class FakeProcessRunner : IProcessRunner
{
    public List<(IReadOnlyList<string> Argv, string? WorkingDirectory, TimeSpan Timeout)> Calls { get; } = [];
    public ProcessRunResult Result { get; set; } = new(1, "", "", false);
    public Exception? ThrowOnRun { get; set; }

    public Task<ProcessRunResult> RunAsync(IReadOnlyList<string> argv, string? workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls.Add((argv.ToArray(), workingDirectory, timeout));
        return ThrowOnRun is { } error ? Task.FromException<ProcessRunResult>(error) : Task.FromResult(Result);
    }
}

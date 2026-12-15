using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Testing;

public sealed class FakeAgentTraceWriter : IAgentTraceWriter
{
    private readonly object _Gate = new();
    public List<AgentTrace> Traces { get; } = [];
    public Exception? ThrowOnWrite { get; set; }
    public bool WaitForCancellation { get; set; }
    public bool ReceivedCancelledToken { get; private set; }

    public async Task WriteAsync(AgentTrace trace, CancellationToken cancellationToken)
    {
        lock (_Gate)
        {
            Traces.Add(trace);
            ReceivedCancelledToken |= cancellationToken.IsCancellationRequested;
        }
        if (ThrowOnWrite is { } failure) throw failure;
        if (WaitForCancellation) await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }
}

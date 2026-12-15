using ReviewForge.Core.Reasoning;

namespace ReviewForge.Core.Ports;

/// <summary>Writes an optional private diagnostic snapshot; never execution-completion evidence.</summary>
public interface IAgentTraceWriter
{
    Task WriteAsync(AgentTrace trace, CancellationToken cancellationToken);
}

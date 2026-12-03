using ReviewForge.Core.Transcripts;

namespace ReviewForge.Core.Ports;

/// <summary>Terminal projections with bounded independent action appends. Reads must enforce expiry and bounded pages.</summary>
public interface ISessionTranscriptStore
{
    Task FinalizeTranscriptAsync(TranscriptSnapshot transcript, CancellationToken ct);
    /// <summary>Append independently captured sessions only after execution completion; never extend existing expiry or restore disabled/expired content.</summary>
    Task AppendTranscriptAsync(TranscriptSnapshot snapshot, CancellationToken ct);
    Task<TranscriptPage> ReadTranscriptAsync(Guid runId, long afterSequence, int count, DateTimeOffset now, CancellationToken ct);
    Task<int> ExpireTranscriptsAsync(DateTimeOffset now, int batchSize, CancellationToken ct);
}

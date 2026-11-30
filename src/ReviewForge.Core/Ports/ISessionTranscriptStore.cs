using ReviewForge.Core.Transcripts;

namespace ReviewForge.Core.Ports;

/// <summary>Immutable terminal projection. Reads (including future export) must enforce expiry and bounded pages.</summary>
public interface ISessionTranscriptStore
{
    Task FinalizeTranscriptAsync(TranscriptSnapshot transcript, CancellationToken ct);
    Task<TranscriptPage> ReadTranscriptAsync(Guid runId, long afterSequence, int count, DateTimeOffset now, CancellationToken ct);
    Task<int> ExpireTranscriptsAsync(DateTimeOffset now, int batchSize, CancellationToken ct);
}

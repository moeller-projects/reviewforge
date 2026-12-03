using System.Collections.Concurrent;
using System.Text.Json;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Transcripts;

namespace ReviewForge.Testing;

public partial class FakeFindingStore : ISessionTranscriptStore
{
    private readonly ConcurrentDictionary<Guid, TranscriptSnapshot> _Transcripts = new();
    public bool ThrowOnTranscriptRead { get; set; }
    public bool ThrowOnTranscriptWrite { get; set; }
    public bool ThrowOnTranscriptCleanup { get; set; }
    public TaskCompletionSource<int> TranscriptCleanupObserved { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _TranscriptCleanupCalls;
    public int TranscriptCleanupCalls => Volatile.Read(ref _TranscriptCleanupCalls);
    public IReadOnlyDictionary<Guid, TranscriptSnapshot> Transcripts => _Transcripts;
    public Task FinalizeTranscriptAsync(TranscriptSnapshot transcript, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnTranscriptWrite) throw new InvalidOperationException("transcript write failure");
        _Transcripts.TryAdd(transcript.RunId, transcript);
        return Task.CompletedTask;
    }
    public async Task AppendTranscriptAsync(TranscriptSnapshot snapshot, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnTranscriptWrite) throw new InvalidOperationException("transcript write failure");
        if (!await IsExecutionFinalizedAsync(snapshot.RunId, ct) && (await GetRunAsync(snapshot.RunId, ct))?.CompletedAt is null)
            throw new InvalidOperationException("Transcript actions require a completed execution.");
        var now = DateTimeOffset.UtcNow;
        if (!TranscriptAppend.CanAppend(snapshot, now)) return;
        _Transcripts.AddOrUpdate(snapshot.RunId,
            _ => TranscriptAppend.Merge(snapshot with { State = "no-agent-session", Sessions = [], Messages = [], Truncated = false, Incomplete = false }, snapshot, now),
            (_, original) => TranscriptAppend.Merge(original, snapshot, now));
    }
    public Task<TranscriptPage> ReadTranscriptAsync(Guid runId, long afterSequence, int count, DateTimeOffset now, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ThrowOnTranscriptRead) throw new InvalidOperationException("transcript read failure");
        if (afterSequence < 0 || count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        if (!_Transcripts.TryGetValue(runId, out var snapshot)) return Task.FromResult(new TranscriptPage("legacy-not-recorded", runId, [], []));
        if (snapshot.State == "disabled") return Task.FromResult(new TranscriptPage("disabled", runId, [], []));
        if (snapshot.ExpiresAt <= now || snapshot.State == "expired") return Task.FromResult(new TranscriptPage("expired", runId, [], []));
        var messages = new List<TranscriptMessage>();
        long? next = null;
        foreach (var message in snapshot.Messages.Where(m => m.Sequence > afterSequence))
        {
            if (messages.Count == count) { next = messages[^1].Sequence; break; }
            messages.Add(message);
            if (JsonSerializer.SerializeToUtf8Bytes(TranscriptPages.Create(snapshot, messages, null)).Length > TranscriptPages.MaxPageBytes)
            { messages.RemoveAt(messages.Count - 1); next = messages[^1].Sequence; break; }
        }
        return Task.FromResult(TranscriptPages.Create(snapshot, messages, next));
    }
    public Task<int> ExpireTranscriptsAsync(DateTimeOffset now, int batchSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (batchSize is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(batchSize));
        if (ThrowOnTranscriptCleanup) throw new InvalidOperationException("transcript cleanup failure");
        Interlocked.Increment(ref _TranscriptCleanupCalls);
        var expired = _Transcripts.Values.Where(t => t.ExpiresAt <= now && t.State is not ("expired" or "disabled")).Take(batchSize).ToArray();
        foreach (var item in expired) _Transcripts[item.RunId] = item with { State = "expired", Sessions = [], Messages = [] };
        TranscriptCleanupObserved.TrySetResult(expired.Length);
        return Task.FromResult(expired.Length);
    }
}

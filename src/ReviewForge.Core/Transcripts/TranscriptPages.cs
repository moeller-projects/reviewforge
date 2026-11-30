namespace ReviewForge.Core.Transcripts;

public static class TranscriptPages
{
    // Actual serialized JSON, not just source text: below the browser client's 8 MiB cap.
    public const int MaxPageBytes = 2 * 1024 * 1024;
    public static TranscriptPage Create(TranscriptSnapshot snapshot, IReadOnlyList<TranscriptMessage> messages, long? next)
    {
        // The collector bounds session metadata separately (at most 100 sessions).
        // Include the whole bounded directory so failed/empty passes never disappear
        // simply because another pass has messages. Repeated headers keep pages standalone.
        var sessions = snapshot.Sessions.ToArray();
        return new(snapshot.State, snapshot.RunId, sessions, messages.ToArray(), next, snapshot.Truncated, snapshot.Incomplete, snapshot.SchemaVersion);
    }
}

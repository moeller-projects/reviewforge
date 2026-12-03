using System.Text.Json;

namespace ReviewForge.Core.Transcripts;

/// <summary>Combines independent terminal observations, never model context. Existing content wins over new content.</summary>
public static class TranscriptAppend
{
    public static bool CanAppend(TranscriptSnapshot snapshot, DateTimeOffset now) =>
        snapshot.ExpiresAt > now && snapshot.State is "available" or "partial" or "truncated" or "empty" or "no-agent-session";

    public static TranscriptSnapshot Merge(TranscriptSnapshot original, TranscriptSnapshot addition, DateTimeOffset now)
    {
        if (original.RunId != addition.RunId) throw new ArgumentException("Transcript run IDs must match.", nameof(addition));
        if (!CanAppend(original, now) || !CanAppend(addition, now)) return original;
        var oldLimits = original.CaptureLimits ?? new();
        var newLimits = addition.CaptureLimits ?? new();
        var limits = new TranscriptLimits(Math.Min(10_000, Math.Min(oldLimits.MaxMessages, newLimits.MaxMessages)),
            Math.Min(10 * 1024 * 1024, Math.Min(oldLimits.MaxRunBytes, newLimits.MaxRunBytes)),
            Math.Min(512 * 1024, Math.Min(oldLimits.MaxContentBytes, newLimits.MaxContentBytes)),
            Math.Min(100, Math.Min(oldLimits.MaxSessions, newLimits.MaxSessions)));
        var sessions = original.Sessions.ToList();
        var messages = original.Messages.ToList();
        var truncated = original.Truncated || addition.Truncated;
        var incomplete = original.Incomplete || addition.Incomplete;
        TranscriptSnapshot Result() => original with
        {
            Sessions = sessions.ToArray(), Messages = messages.ToArray(), Truncated = truncated, Incomplete = incomplete,
            CaptureLimits = limits,
            State = truncated ? "truncated" : incomplete ? "partial" : sessions.Count == 0 ? "no-agent-session" : messages.Count == 0 ? "empty" : "available"
        };
        // Reserve room for state/flag changes; count each serialized block once, not the whole run per row.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Result()).Length + 32;
        bool Fits<T>(T value)
        {
            var size = JsonSerializer.SerializeToUtf8Bytes(value).Length + 1;
            if ((long)bytes + size > limits.MaxRunBytes) return false;
            bytes += size;
            return true;
        }
        foreach (var session in addition.Sessions)
        {
            if (sessions.Count >= Math.Min(limits.MaxSessions, limits.MaxMessages)) { truncated = true; break; }
            // Every appended observation gets its own identity, even if a caller reuses a snapshot.
            var id = Guid.NewGuid();
            var appendedSession = session with { SessionId = id };
            if (!Fits(appendedSession)) { truncated = true; break; }
            sessions.Add(appendedSession);
            foreach (var message in addition.Messages.Where(m => m.SessionId == session.SessionId))
            {
                if (messages.Count >= limits.MaxMessages) { truncated = true; break; }
                var text = message.Text is null ? null : TranscriptProjection.Bound(message.Text, limits.MaxContentBytes);
                var bounded = message with { SessionId = id, Sequence = messages.Count == 0 ? 1 : messages[^1].Sequence + 1,
                    Text = text, Truncated = message.Truncated || text != message.Text };
                if (!Fits(bounded)) { truncated = true; break; }
                messages.Add(bounded);
                truncated |= bounded.Truncated;
            }
        }
        return Result();
    }
}

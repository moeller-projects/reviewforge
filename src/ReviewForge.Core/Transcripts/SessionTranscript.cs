using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Core.Transcripts;

public sealed record TranscriptLimits(int MaxMessages = 10_000, int MaxRunBytes = 10 * 1024 * 1024,
    int MaxContentBytes = 512 * 1024, int MaxSessions = 100);
public sealed record TranscriptSession(Guid SessionId, string Stage, string Profile, string Pass,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, bool Incomplete, TokenUsageDiagnostic? Usage = null);
/// <summary>A conversation observation, not evidence of a tool's side effects. No inferred message time.</summary>
public sealed record TranscriptMessage(long Sequence, Guid SessionId, string Role, string Kind, string? Text,
    string? CallId = null, string? ToolName = null, string Origin = "framework-history", bool Truncated = false);
public sealed record TranscriptSnapshot(Guid RunId, string State, DateTimeOffset CompletedAt, DateTimeOffset ExpiresAt,
    IReadOnlyList<TranscriptSession> Sessions, IReadOnlyList<TranscriptMessage> Messages, bool Truncated, bool Incomplete,
    int SchemaVersion = 1, TranscriptLimits? CaptureLimits = null);
public sealed record TranscriptPage(string State, Guid RunId, IReadOnlyList<TranscriptSession> Sessions,
    IReadOnlyList<TranscriptMessage> Messages, long? NextSequence = null, bool Truncated = false, bool Incomplete = false,
    int SchemaVersion = 1, string Coverage = "native review, author-commanded fix, resolve triage and fix sessions; read-only finding verification sessions; direct finding-to-thread comparison sessions including terminal UI actions; historical direct finding-verifier exchanges; framework-observed history; compaction and failures may omit content; chat-option instructions excluded");

/// <summary>Run-owned, content-free when disabled. Projects immediately; never keeps SDK/raw objects.</summary>
public sealed class RunTranscriptCollector(Guid runId, TranscriptLimits? limits)
{
    private readonly object _Gate = new();
    private readonly List<TranscriptSession> _Sessions = [];
    private readonly List<TranscriptMessage> _Messages = [];
    private int _Bytes;
    private bool _Truncated;
    private bool _Incomplete;
    public bool Enabled => limits is not null;
    private bool _CaptureFailed;
    public bool CaptureFailed { get { lock (_Gate) return _CaptureFailed; } }
    internal void MarkCaptureFailed() { lock (_Gate) { _CaptureFailed = true; _Incomplete = true; } }

    public void Retain(string stage, string profile, string pass, DateTimeOffset startedAt, DateTimeOffset endedAt,
        bool incomplete, IEnumerable<ChatMessage> history, TokenUsageDiagnostic? usage = null,
        bool directChat = false)
    {
        try { RetainCore(stage, profile, pass, startedAt, endedAt, incomplete, history, usage, directChat); }
        catch
        {
            MarkCaptureFailed();
            throw;
        }
    }

    private void RetainCore(string stage, string profile, string pass, DateTimeOffset startedAt, DateTimeOffset endedAt,
        bool incomplete, IEnumerable<ChatMessage> history, TokenUsageDiagnostic? usage, bool directChat)
    {
        if (limits is null) return;
        lock (_Gate)
        {
            _Incomplete |= incomplete;
            // Bound identities as well as message content, including empty invocations.
            if (_Sessions.Count >= Math.Min(limits.MaxMessages, Math.Min(100, limits.MaxSessions))) { _Truncated = true; return; }
            var id = Guid.NewGuid();
            var retainedSession = new TranscriptSession(id, TranscriptProjection.Bound(TranscriptProjection.Redact(stage), 128),
                TranscriptProjection.Bound(TranscriptProjection.Redact(profile), 128), TranscriptProjection.Bound(TranscriptProjection.Redact(pass), 128), startedAt, endedAt, incomplete, usage);
            var sessionBytes = JsonSerializer.SerializeToUtf8Bytes(retainedSession).Length;
            if (_Bytes + sessionBytes + 512 > limits.MaxRunBytes) { _Truncated = true; return; }
            _Sessions.Add(retainedSession);
            _Bytes += sessionBytes + 1;
            foreach (var message in history)
            foreach (var content in message.Contents)
            {
                if (_Messages.Count >= limits.MaxMessages || _Bytes >= limits.MaxRunBytes) { _Truncated = true; return; }
                var projected = TranscriptProjection.Project(message.Role.Value, content, id) with { Sequence = _Messages.Count + 1 };
                if (directChat) projected = projected with { Origin = "direct-chat-exchange" };
                var availableBytes = limits.MaxRunBytes - _Bytes - 512;
                if (availableBytes < JsonSerializer.SerializeToUtf8Bytes(projected with { Text = "" }).Length + 1)
                { _Truncated = true; return; }
                var budget = Math.Min(limits.MaxContentBytes, availableBytes);
                var text = TranscriptProjection.Bound(projected.Text ?? "", budget);
                var truncated = projected.Truncated || text != projected.Text;
                // A single message must fit the actual JSON page budget even with escaping.
                while (JsonSerializer.SerializeToUtf8Bytes(projected with { Text = text }).Length + 1 > Math.Min(1024 * 1024, availableBytes))
                { text = TranscriptProjection.Bound(text, Encoding.UTF8.GetByteCount(text) / 2); truncated = true; }
                _Bytes += JsonSerializer.SerializeToUtf8Bytes(projected with { Text = text }).Length + 1;
                _Truncated |= truncated;
                _Messages.Add(projected with { Sequence = _Messages.Count + 1, Text = text, Truncated = truncated });
            }
        }
    }

    public TranscriptSnapshot Snapshot(DateTimeOffset completedAt, DateTimeOffset expiresAt)
    {
        lock (_Gate) return new(runId, !Enabled ? "disabled" : _Truncated ? "truncated" : _Incomplete ? "partial" :
            _Sessions.Count == 0 ? "no-agent-session" : _Messages.Count == 0 ? "empty" : "available",
            completedAt, expiresAt, _Sessions.ToArray(), _Messages.ToArray(), _Truncated, _Incomplete, CaptureLimits: limits);
    }
}

/// <summary>Allowlisted projection only. Redaction reduces known credential exposure, not arbitrary source secrets.</summary>
public static class TranscriptProjection
{
    private static readonly Regex Secrets = new(
        "(?im)((?:authorization|cookie|set-cookie)[\\\"']?\\s*[:=]\\s*[^\\r\\n]+|(?:bearer|basic)\\s+[A-Za-z0-9._~+/=-]+|sk-[A-Za-z0-9_-]{8,}|(?:api[_-]?key|access[_-]?token|refresh[_-]?token|password|secret|token|REVIEWFORGE_ADO_PAT|OPENAI_API_KEY)\\s*[\\\"']?\\s*[:=]\\s*[\\\"']?[^\\s\\\"',;}]+)",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex Pem = new("-----BEGIN [^-]+-----[\\s\\S]*?-----END [^-]+-----", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SecretKey = new("authorization|cookie|password|secret|token|api.?key|credential|protecteddata", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    public static string Redact(string value)
    {
        try { return Secrets.Replace(Pem.Replace(value, "[redacted]"), "[redacted]"); }
        catch (RegexMatchTimeoutException) { return "[redacted: input exceeded redaction budget]"; }
    }
    public static string Bound(string value, int bytes)
    {
        if (bytes <= 0) return "";
        if (Encoding.UTF8.GetByteCount(value) <= bytes) return value;
        var builder = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
        { if (rune.Utf8SequenceLength > bytes) break; builder.Append(rune.ToString()); bytes -= rune.Utf8SequenceLength; }
        return builder.ToString();
    }
    public static TranscriptMessage Project(string role, AIContent content, Guid sessionId)
    {
        var safeRole = role is "user" or "assistant" or "tool" or "system" ? role : "unknown";
        return content switch
        {
            TextContent t => new(0, sessionId, safeRole, "text", Redact(t.Text), Origin:
                safeRole == "assistant" && t.AdditionalProperties?.TryGetValue(TaskDoneGuardChatClient.TranscriptOriginKey, out var guard) == true
                    && (guard is true || guard is JsonElement { ValueKind: JsonValueKind.True }) ? "application-task-done-guard" : "framework-history"),
            TextReasoningContent r => new(0, sessionId, safeRole, "provider-exposed-reasoning", Redact(r.Text ?? "")),
            FunctionCallContent c => Tool(sessionId, safeRole, "tool-call", c.Arguments, c.CallId, c.Name),
            FunctionResultContent r when r.Exception is not null => new(0, sessionId, safeRole, "tool-result",
                "[tool result exception omitted]", Bound(Redact(r.CallId), 256)),
            FunctionResultContent r when CanProject(r.Result) => Tool(sessionId, safeRole, "tool-result", r.Result, r.CallId, null),
            FunctionResultContent r => new(0, sessionId, safeRole, "unsupported", "[unsupported tool result]", Bound(Redact(r.CallId), 256)),
            _ => new(0, sessionId, safeRole, "unsupported", "[unsupported content]")
        };
    }
    private static bool CanProject(object? value) => value is null or string or bool or byte or short or int or long or float or double or decimal or JsonElement or IDictionary<string, object?> or object?[];
    private static TranscriptMessage Tool(Guid id, string role, string kind, object? value, string callId, string? name)
    {
        using var stream = new MemoryStream();
        var truncated = false;
        var nodes = 512;
        using (var writer = new Utf8JsonWriter(stream)) Write(writer, value, 0, ref nodes, ref truncated);
        return new(0, id, role, kind, Encoding.UTF8.GetString(stream.ToArray()),
            Bound(Redact(callId), 256), name is null ? null : Bound(Redact(name), 256), Truncated: truncated);
    }
    private static bool AtLimit(Utf8JsonWriter writer, int nodes) => nodes <= 0 || writer.BytesCommitted + writer.BytesPending > 512 * 1024;
    private static void Write(Utf8JsonWriter writer, object? value, int depth, ref int nodes, ref bool truncated)
    {
        if (depth > 16 || AtLimit(writer, nodes)) { truncated = true; writer.WriteStringValue("[projection truncated]"); return; }
        nodes--;
        switch (value)
        {
            case null: writer.WriteNullValue(); break;
            case string s:
                var redacted = Redact(s);
                var bounded = Bound(redacted, 512 * 1024);
                truncated |= redacted != bounded;
                writer.WriteStringValue(bounded); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case byte or short or int or long or decimal: writer.WriteNumberValue(Convert.ToDecimal(value)); break;
            case float or double:
                var number = Convert.ToDouble(value);
                if (double.IsFinite(number)) writer.WriteNumberValue(number); else writer.WriteNullValue();
                break;
            case JsonElement element:
                switch (element.ValueKind)
                {
                    case JsonValueKind.Object:
                        writer.WriteStartObject();
                        foreach (var p in element.EnumerateObject())
                        {
                            if (AtLimit(writer, nodes)) { truncated = true; break; }
                            writer.WritePropertyName(Bound(Redact(p.Name), 256));
                            if (IsSecret(p.Name)) { nodes--; writer.WriteStringValue("[redacted]"); }
                            else Write(writer, p.Value, depth + 1, ref nodes, ref truncated);
                        }
                        writer.WriteEndObject(); break;
                    case JsonValueKind.Array:
                        writer.WriteStartArray();
                        foreach (var item in element.EnumerateArray())
                        { if (AtLimit(writer, nodes)) { truncated = true; break; } Write(writer, item, depth + 1, ref nodes, ref truncated); }
                        writer.WriteEndArray(); break;
                    case JsonValueKind.String: Write(writer, element.GetString(), depth + 1, ref nodes, ref truncated); break;
                    case JsonValueKind.Number:
                        if (element.TryGetDecimal(out var numberValue)) writer.WriteNumberValue(numberValue);
                        else writer.WriteStringValue("[unsupported number]");
                        break;
                    case JsonValueKind.True: writer.WriteBooleanValue(true); break;
                    case JsonValueKind.False: writer.WriteBooleanValue(false); break;
                    default: writer.WriteNullValue(); break;
                }
                break;
            case IDictionary<string, object?> dictionary:
                writer.WriteStartObject();
                foreach (var pair in dictionary)
                {
                    if (AtLimit(writer, nodes)) { truncated = true; break; }
                    writer.WritePropertyName(Bound(Redact(pair.Key), 256));
                    if (IsSecret(pair.Key)) { nodes--; writer.WriteStringValue("[redacted]"); }
                    else Write(writer, pair.Value, depth + 1, ref nodes, ref truncated);
                }
                writer.WriteEndObject(); break;
            case object?[] array:
                writer.WriteStartArray();
                foreach (var item in array)
                { if (AtLimit(writer, nodes)) { truncated = true; break; } Write(writer, item, depth + 1, ref nodes, ref truncated); }
                writer.WriteEndArray(); break;
            default: writer.WriteStringValue("[unsupported value]"); break;
        }
    }
    private static bool IsSecret(string key)
    { try { return SecretKey.IsMatch(key); } catch (RegexMatchTimeoutException) { return true; } }
}

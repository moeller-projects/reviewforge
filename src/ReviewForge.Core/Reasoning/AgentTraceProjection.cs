using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;

namespace ReviewForge.Core.Reasoning;

/// <summary>Allowlisted, bounded projection; never serialize an SDK content object or opaque provider state.</summary>
public static class AgentTraceProjection
{
    public static AgentTrace Create(AgentTraceCorrelation correlation, Guid passId, ToolProfile profile,
        DateTimeOffset startedAtUtc, DateTimeOffset endedAtUtc, AgentTraceOutcome outcome,
        IEnumerable<ChatMessage> history, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var projection = new Projection(cancellationToken);
        var messages = new List<AgentTraceMessage>();
        var parts = 0;
        foreach (var message in history)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (messages.Count >= 256 || parts >= 1024 || projection.Exhausted) { projection.Omit(); break; }
            var contents = new List<AgentTraceContent>();
            foreach (var content in message.Contents)
            {
                if (++parts > 1024 || projection.Exhausted) { projection.Omit(); break; }
                contents.Add(content switch
                {
                    TextContent text => new("text", projection.Text(text.Text)),
                    TextReasoningContent reasoning => new("reasoning-summary", projection.Text(reasoning.Text)),
                    FunctionCallContent call => new("tool-call", projection.Json(call.Arguments),
                        projection.Text(call.CallId), projection.Text(call.Name)),
                    FunctionResultContent result => new("tool-result", projection.Json(result.Result), projection.Text(result.CallId)),
                    _ => new("unsupported", projection.Unsupported()),
                });
            }
            var role = message.Role == ChatRole.User ? "user" : message.Role == ChatRole.Assistant ? "assistant"
                : message.Role == ChatRole.Tool ? "tool" : message.Role == ChatRole.System ? "system" : "unsupported";
            messages.Add(new(role, contents));
        }
        return new(correlation.RunId, passId, correlation.RunKind.ToString(), correlation.Stage.ToString(), profile.ToString(),
            startedAtUtc, endedAtUtc, outcome.ToString().ToLowerInvariant(), projection.Omissions > 0,
            projection.Omissions, projection.Redacted, messages);
    }

    private sealed class Projection(CancellationToken cancellationToken)
    {
        private const string Truncated = "[truncated]";
        private const string Redaction = "[redacted]";
        private static readonly Regex Credentials = new(
            "(?i)(?:authorization[\\\"']?\\s*[:=]\\s*[^\\r\\n]+|(?:bearer|basic)\\s+\\S+|(?:api[_-]?key|access[_-]?token|refresh[_-]?token|token|password|secret|pat)[\\\"']?\\s*[:=]\\s*[\\\"']?[^\\s,;\\\"']+|sk-[a-zA-Z0-9_-]+|https?://[^\\s/@]+:[^\\s/@]+@|-----BEGIN[\\s\\S]*)",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        private int _Characters;
        private int _Nodes;
        public int Omissions { get; private set; }
        public bool Redacted { get; private set; }
        public bool Exhausted => _Characters >= 1_000_000 || _Nodes >= 4096;
        public void Omit() => Omissions++;
        public string Unsupported() { Omit(); return "[unsupported content]"; }

        public string Text(string? text)
        {
            cancellationToken.ThrowIfCancellationRequested();
            text ??= string.Empty;
            var limit = Math.Min(16_384, Math.Max(0, 1_000_000 - _Characters));
            var truncated = text.Length > limit;
            if (truncated)
            {
                // Keep UTF-16 pairs intact before JSON's UTF-8 encoding.
                if (limit > 0 && char.IsHighSurrogate(text[limit - 1])) limit--;
                text = text[..limit];
                Omit();
            }
            _Characters += text.Length;
            var cleaned = Credentials.Replace(text, Redaction);
            Redacted |= !string.Equals(text, cleaned, StringComparison.Ordinal);
            return truncated ? cleaned + Truncated : cleaned;
        }

        public string Json(object? value) => JsonSerializer.Serialize(Value(value, 0));

        private object? Value(object? value, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++_Nodes > 4096 || depth >= 8 || Exhausted) { Omit(); return Truncated; }
            switch (value)
            {
                case null: return null;
                case string text: return Text(text);
                case bool or byte or sbyte or short or ushort or int or uint or long or ulong or decimal: return value;
                case float number when float.IsFinite(number): return number;
                case double number when double.IsFinite(number): return number;
                case JsonElement element: return Element(element, depth);
                case Dictionary<string, object?> dictionary:
                {
                    var result = new Dictionary<string, object?>();
                    foreach (var pair in dictionary)
                    {
                        if (result.Count >= 64 || Exhausted) { Omit(); break; }
                        result[Text(pair.Key)] = Sensitive(pair.Key) ? Redact() : Value(pair.Value, depth + 1);
                    }
                    return result;
                }
                case object?[] array: return Items(array, depth);
                case List<object?> list: return Items(list, depth);
                default: return Unsupported();
            }
        }

        private object? Element(JsonElement element, int depth)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Null: return null;
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.String: return Text(element.GetString());
                case JsonValueKind.Number:
                    if (element.TryGetDecimal(out var number)) return number;
                    if (element.TryGetDouble(out var real) && double.IsFinite(real)) return real;
                    return Unsupported();
                case JsonValueKind.Array:
                {
                    var items = new List<object?>();
                    foreach (var item in element.EnumerateArray())
                    {
                        if (items.Count >= 64 || Exhausted) { Omit(); break; }
                        items.Add(Value(item, depth + 1));
                    }
                    return items;
                }
                case JsonValueKind.Object:
                {
                    var result = new Dictionary<string, object?>();
                    foreach (var property in element.EnumerateObject())
                    {
                        if (result.Count >= 64 || Exhausted) { Omit(); break; }
                        result[Text(property.Name)] = Sensitive(property.Name) ? Redact() : Value(property.Value, depth + 1);
                    }
                    return result;
                }
                default: return Unsupported();
            }
        }

        private List<object?> Items(IEnumerable<object?> values, int depth)
        {
            var result = new List<object?>();
            foreach (var item in values)
            {
                if (result.Count >= 64 || Exhausted) { Omit(); break; }
                result.Add(Value(item, depth + 1));
            }
            return result;
        }

        private static bool Sensitive(string key)
        {
            // Bound key inspection too; enormous names are not a safe place to hide values.
            if (key.Length > 256) return true;
            var normalized = key.Replace("_", "").Replace("-", "");
            return normalized.Contains("password", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("secret", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("token", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("authorization", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("apikey", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("credential", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("protecteddata", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("rawrepresentation", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("continuation", StringComparison.OrdinalIgnoreCase)
                   || normalized.Equals("pat", StringComparison.OrdinalIgnoreCase);
        }

        private string Redact() { Redacted = true; return Redaction; }
    }
}

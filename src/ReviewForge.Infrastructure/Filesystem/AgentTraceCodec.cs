using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ReviewForge.Core.Reasoning;

namespace ReviewForge.Infrastructure.Filesystem;

/// <summary>Encodes a bounded chronological prefix without accessing trace storage.</summary>
internal static class AgentTraceCodec
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static (byte[] Json, byte[] Markdown) Encode(AgentTrace trace, long maxPassBytes, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        if (trace.Messages.Count > 4096 || trace.RunKind.Length > 1024 || trace.Stage.Length > 1024 ||
            trace.Profile.Length > 1024 || trace.Outcome.Length > 1024 || trace.OmittedContentCount < 0)
            throw new IOException("Trace projection exceeds traversal limits.");
        var parts = new List<(int Message, AgentTraceContent Content)>();
        var count = 0;
        long characters = 0;
        var accepting = true;
        for (var i = 0; i < trace.Messages.Count; i++)
        {
            CheckBudget(watch, token);
            var message = trace.Messages[i];
            if (message.Role.Length > 1024 || message.Contents.Count > 16384 - count)
                throw new IOException("Trace projection exceeds traversal limits.");
            count += message.Contents.Count;
            foreach (var part in message.Contents)
            {
                var length = (long)part.Text.Length + part.Kind.Length + (part.CallId?.Length ?? 0) + (part.Name?.Length ?? 0);
                characters += length;
                accepting &= length <= 1024 * 1024 && characters <= 8 * 1024 * 1024;
                if (accepting) parts.Add((i, part));
            }
        }

        (byte[] Json, byte[] Markdown) Render(int take)
        {
            CheckBudget(watch, token);
            var messages = parts.Take(take).GroupBy(p => p.Message)
                .Select(g => new AgentTraceMessage(trace.Messages[g.Key].Role, g.Select(p => p.Content).ToArray())).ToArray();
            var projected = trace with
            {
                Messages = messages,
                Truncated = trace.Truncated || take < count,
                OmittedContentCount = checked(trace.OmittedContentCount + count - take)
            };
            var result = (JsonSerializer.SerializeToUtf8Bytes(projected, JsonOptions),
                Encoding.UTF8.GetBytes(RenderMarkdown(projected)));
            CheckBudget(watch, token);
            return result;
        }

        var best = Render(0);
        if ((long)best.Json.Length + best.Markdown.Length > maxPassBytes)
            throw new IOException("Trace metadata exceeds pass budget.");
        var low = 0;
        var high = parts.Count;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            var candidate = Render(middle);
            if ((long)candidate.Json.Length + candidate.Markdown.Length <= maxPassBytes)
            {
                low = middle;
                best = candidate;
            }
            else high = middle - 1;
        }
        return best;
    }

    private static string RenderMarkdown(AgentTrace trace)
    {
        var builder = new StringBuilder("# Agent trace\n\n" +
            "Coverage: archival retained session history, not exact requests.\n" +
            "No hidden chain-of-thought; readable reasoning is a provider-exposed summary only.\n" +
            "System instructions are not included. Synthetic text is not proof of physical provider calls.\n" +
            "Unmatched calls have result unavailable. Files remain sensitive; this is not a resumable session.\n\n");
        Block(JsonSerializer.Serialize(trace with { Messages = [] }, JsonOptions));
        var results = trace.Messages.SelectMany(m => m.Contents).Where(p => p.Kind == "tool-result")
            .Select(p => p.CallId).Where(id => id is not null).ToHashSet(StringComparer.Ordinal);
        foreach (var message in trace.Messages)
        {
            builder.Append("## Message\n\n");
            Block(message.Role);
            foreach (var content in message.Contents)
            {
                builder.Append("### Content\n\n");
                Block($"Kind: {content.Kind}\nCall ID: {content.CallId}\nTool name: {content.Name}\n\n{content.Text}");
                if (content.Kind == "tool-call" && (content.CallId is null || !results.Contains(content.CallId)))
                    builder.Append("Result unavailable.\n\n");
            }
        }
        return builder.ToString();

        void Block(string text)
        {
            // Encode HTML even inside fences: downstream Markdown viewers need no raw HTML support.
            text = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal);
            var longest = 0;
            var current = 0;
            foreach (var character in text)
            {
                current = character == '`' ? current + 1 : 0;
                longest = Math.Max(longest, current);
            }
            var fence = new string('`', Math.Max(3, longest + 1));
            builder.Append(fence).Append('\n').Append(text).Append('\n').Append(fence).Append("\n\n");
        }
    }

    private static void CheckBudget(Stopwatch watch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (watch.Elapsed > TimeSpan.FromSeconds(2)) throw new IOException("Trace work time budget exceeded.");
    }
}

using System.Text;
using ReviewForge.Core.Domain;

namespace ReviewForge.Core.Commits;

/// <summary>Builds stable commit messages for resolve changes.</summary>
public static class ConventionalCommitBuilder
{
    public const string RunTrailerName = "ReviewForge-Run";
    public const string ThreadTrailerName = "ReviewForge-Thread";
    public const string AiDraftedTrailerName = "ReviewForge-AI-Drafted";
    public const int MaxSubjectLength = 72;
    private const int BodyWrapWidth = 72;

    public static string BuildResolve(
        Guid runId, int prId, int threadId, string category, string filePath, string rationale, string evidence,
        IReadOnlyList<int>? relatedThreadIds = null)
    {
        var type = category.ToLowerInvariant() switch
        {
            "performance" => "perf",
            "docs" => "docs",
            "style" => "style",
            "test" => "test",
            _ => "fix",
        };
        var segments = filePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var scopeText = segments.Length > 1 ? segments[0] : Path.GetFileNameWithoutExtension(segments[0]);
        var scope = new string(scopeText.ToLowerInvariant()
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '-').ToArray()).Trim('-', '.');
        var prefix = scope.Length == 0 ? $"{type}: " : $"{type}({scope}): ";
        var subject = StripTrailingPeriod(prefix + OneLine(rationale));
        if (subject.Length > MaxSubjectLength)
            subject = StripTrailingPeriod(subject[..MaxSubjectLength].TrimEnd());

        var sb = new StringBuilder(subject).Append("\n\n");
        AppendWrapped(sb, $"- resolve thread #{threadId} in `{OneLine(filePath)}` — {OneLine(rationale)}");
        if (!string.IsNullOrWhiteSpace(evidence)) AppendWrapped(sb, $"- Evidence: {OneLine(evidence)}");
        var ids = (relatedThreadIds ?? [threadId]).Distinct().Order().ToArray();
        foreach (var id in ids) AppendWrapped(sb, $"- References review thread #{id}");
        sb.Append('\n');
        foreach (var id in ids) sb.Append("Refs: !").Append(prId).Append(" thread ").Append(id).Append('\n');
        sb.Append(RunTrailerName).Append(": ").Append(runId.ToString("D")).Append('\n');
        foreach (var id in ids) sb.Append(ThreadTrailerName).Append(": ").Append(id).Append('\n');
        sb.Append(AiDraftedTrailerName).Append(": true\n");
        return sb.ToString();
    }

    public static string SubjectOf(string message) => message.Split('\n', 2)[0].TrimEnd('\r');

    private static string StripTrailingPeriod(string subject) => subject.TrimEnd().TrimEnd('.');

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static void AppendWrapped(StringBuilder sb, string bullet)
    {
        const string indent = "  ";
        var remaining = bullet;
        var first = true;
        while (true)
        {
            var width = first ? BodyWrapWidth : BodyWrapWidth - indent.Length;
            if (remaining.Length <= width)
            {
                if (!first) sb.Append(indent);
                sb.Append(remaining).Append('\n');
                return;
            }

            var breakAt = remaining.LastIndexOf(' ', width);
            if (breakAt <= 0) breakAt = width;
            if (!first) sb.Append(indent);
            sb.Append(remaining[..breakAt]).Append('\n');
            remaining = remaining[breakAt..].TrimStart();
            first = false;
        }
    }
}

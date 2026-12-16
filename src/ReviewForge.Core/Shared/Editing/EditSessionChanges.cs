namespace ReviewForge.Core.Editing;

/// <summary>Tracks merged edit ranges in current-file coordinates. No edit resolution or IO.</summary>
internal sealed class EditSessionChanges
{
    private readonly Dictionary<string, SessionRange> _Ranges = new(StringComparer.Ordinal);

    internal SessionRange? GetRange(string path) => _Ranges.GetValueOrDefault(path);

    internal void Remove(string path) => _Ranges.Remove(path);

    internal void Record(string path, IReadOnlyList<EditOutcome> outcomes)
    {
        foreach (var o in outcomes.OrderByDescending(o => o.FromLine))
        {
            var f = o.FromLine;
            var t = o.ToLine;
            var replacement = o.ReplacementLineCount;
            if (!_Ranges.TryGetValue(path, out var current))
            {
                _Ranges[path] = new SessionRange(f, f + replacement - 1);
                continue;
            }

            var delta = replacement - (t - f + 1);
            if (f > current.EndLine)
            {
                _Ranges[path] = current with {EndLine = Math.Max(current.EndLine, f + replacement - 1)};
            }
            else if (current.StartLine > t)
            {
                _Ranges[path] = new SessionRange(
                    current.StartLine + delta, current.EndLine + delta);
            }
            else
            {
                var shiftedStart = ShiftBoundary(current.StartLine, f, t, delta);
                var shiftedEnd = ShiftBoundary(current.EndLine, f, t, delta);
                _Ranges[path] = new SessionRange(
                    Math.Min(shiftedStart, f),
                    Math.Max(shiftedEnd, f + replacement - 1));
            }
        }
    }

    private static int ShiftBoundary(int boundary, int from, int to, int delta)
        => boundary > to ? boundary + delta : boundary >= from ? from : boundary;

    internal sealed record SessionRange(int StartLine, int EndLine);
}

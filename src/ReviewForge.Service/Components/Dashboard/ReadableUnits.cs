using System.Globalization;

namespace ReviewForge.Service.Components.Dashboard;

/// <summary>Display-only formatting. Raw measurements remain unchanged for sorting and calculations.</summary>
public static class ReadableUnits
{
    private static readonly (double Milliseconds, string Label)[] DurationUnits =
        [(0.000001, "ns"), (0.001, "µs"), (1, "ms"), (1000, "s"), (60000, "min"), (3600000, "h"), (86400000, "d")];
    private static readonly (decimal Scale, string Suffix)[] CountUnits =
        [(1, ""), (1000, "K"), (1000000, "M"), (1000000000, "B"), (1000000000000, "T")];

    public static string Duration(double? milliseconds)
    {
        if (!ValidDuration(milliseconds)) return "unavailable";
        var value = milliseconds!.Value;
        if (value == 0) return "0 ms";
        var index = 0;
        // Promote after rounding too, so a near-boundary measurement never reads 1000 ms or 60 s.
        while (index < DurationUnits.Length - 1 &&
            Math.Round(value / DurationUnits[index].Milliseconds, 2, MidpointRounding.AwayFromZero) >=
            DurationUnits[index + 1].Milliseconds / DurationUnits[index].Milliseconds)
            index++;
        var unit = DurationUnits[index];
        var scaled = value / unit.Milliseconds;
        return (scaled < 0.01 ? "<0.01" : Math.Round(scaled, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture)) + " " + unit.Label;
    }

    public static string ExactMilliseconds(double? value) => ValidDuration(value)
        ? value!.Value.ToString("R", CultureInfo.InvariantCulture) + " ms" : "unavailable";

    public static string Count(long? value) => value?.ToString("N0", CultureInfo.InvariantCulture) ?? "unavailable";

    public static string ExactTokens(long? value) => value is >= 0 ? Count(value) + " tokens" : "unavailable";

    public static string Tokens(long? value)
    {
        if (value is null or < 0) return "unavailable";
        var index = 0;
        while (index < CountUnits.Length - 1 && decimal.Round(value.Value / CountUnits[index].Scale, 2, MidpointRounding.AwayFromZero) >= 1000)
            index++;
        var unit = CountUnits[index];
        return decimal.Round(value.Value / unit.Scale, 2, MidpointRounding.AwayFromZero).ToString("0.##", CultureInfo.InvariantCulture) + unit.Suffix + " tokens";
    }

    private static bool ValidDuration(double? value) => value is { } ms && double.IsFinite(ms) && ms >= 0;
}

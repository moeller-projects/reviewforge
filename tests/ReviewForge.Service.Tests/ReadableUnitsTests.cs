using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class ReadableUnitsTests
{
    [Theory]
    [InlineData(null, "unavailable")]
    [InlineData(-1d, "unavailable")]
    [InlineData(double.NaN, "unavailable")]
    [InlineData(double.PositiveInfinity, "unavailable")]
    [InlineData(0d, "0 ms")]
    [InlineData(0.000000000001d, "<0.01 ns")]
    [InlineData(0.000001d, "1 ns")]
    [InlineData(0.25d, "250 µs")]
    [InlineData(12.5d, "12.5 ms")]
    [InlineData(1000d, "1 s")]
    [InlineData(1500d, "1.5 s")]
    [InlineData(90000d, "1.5 min")]
    [InlineData(7200000d, "2 h")]
    [InlineData(86400000d, "1 d")]
    [InlineData(999.999d, "1 s")]
    [InlineData(59999.9d, "1 min")]
    public void Durations_choose_readable_units(double? value, string expected) =>
        Assert.Equal(expected, ReadableUnits.Duration(value));

    [Theory]
    [InlineData(null, "unavailable")]
    [InlineData(0L, "0")]
    [InlineData(12345L, "12,345")]
    public void Counts_remain_exact(long? value, string expected) =>
        Assert.Equal(expected, ReadableUnits.Count(value));

    [Theory]
    [InlineData(null, "unavailable")]
    [InlineData(-1L, "unavailable")]
    [InlineData(0L, "0 tokens")]
    [InlineData(950L, "950 tokens")]
    [InlineData(1500L, "1.5K tokens")]
    [InlineData(125000L, "125K tokens")]
    [InlineData(2400000L, "2.4M tokens")]
    [InlineData(1000000000L, "1B tokens")]
    [InlineData(999999L, "1M tokens")]
    [InlineData(1000000000000L, "1T tokens")]
    public void Tokens_use_compact_decimal_counts(long? value, string expected) =>
        Assert.Equal(expected, ReadableUnits.Tokens(value));

    [Theory]
    [InlineData(null, "unavailable")]
    [InlineData(-1L, "unavailable")]
    [InlineData(0L, "0 tokens")]
    [InlineData(999999L, "999,999 tokens")]
    public void Exact_tokens_preserve_precision_without_treating_missing_or_invalid_usage_as_zero(long? value, string expected) =>
        Assert.Equal(expected, ReadableUnits.ExactTokens(value));

    [Fact]
    public void Exact_duration_preserves_original_measurement()
    {
        Assert.Equal("90000.125 ms", ReadableUnits.ExactMilliseconds(90000.125));
        Assert.Equal("1E-18 ms", ReadableUnits.ExactMilliseconds(1e-18));
        Assert.Equal("unavailable", ReadableUnits.ExactMilliseconds(null));
        Assert.Equal("unavailable", ReadableUnits.ExactMilliseconds(double.NegativeInfinity));
        Assert.Equal("unavailable", ReadableUnits.ExactMilliseconds(-1));
    }
}

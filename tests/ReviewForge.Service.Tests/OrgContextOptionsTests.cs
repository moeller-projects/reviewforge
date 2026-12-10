using System.ComponentModel.DataAnnotations;
using Xunit;
using ReviewForge.Core.OrgContext;

namespace ReviewForge.Service.Tests;

public sealed class OrgContextOptionsTests
{
    [Fact]
    public void Defaults_are_disabled_and_valid()
    {
        var options = new OrgContextOptions();
        Assert.False(options.Enabled);
        Assert.False(options.ToolsEnabled);
        Assert.Empty(options.Validate(new(options)));
    }

    [Theory]
    [InlineData("SyncInterval", "00:04:59")]
    [InlineData("SyncInterval", "1.00:00:01")]
    [InlineData("SyncConcurrency", "0")]
    [InlineData("SyncConcurrency", "9")]
    [InlineData("SearchTimeoutSeconds", "0")]
    [InlineData("SearchTimeoutSeconds", "61")]
    [InlineData("MaxHitsPerSearch", "0")]
    [InlineData("MaxHitsPerSearch", "501")]
    [InlineData("MaxSearchesPerRun", "0")]
    [InlineData("MaxSearchesPerRun", "101")]
    [InlineData("MaxReadsPerRun", "0")]
    [InlineData("MaxReadsPerRun", "201")]
    [InlineData("MaxRepositorySizeMb", "0")]
    [InlineData("MaxFileBytes", "0")]
    [InlineData("RipgrepPath", " ")]
    public void Rejects_invalid_bounds(string property, string value)
    {
        var options = new OrgContextOptions();
        var prop = typeof(OrgContextPolicy).GetProperty(property)!;
        prop.SetValue(options, prop.PropertyType == typeof(int) ? int.Parse(value) : prop.PropertyType == typeof(TimeSpan) ? TimeSpan.Parse(value) : value);
        Assert.NotEmpty(options.Validate(new ValidationContext(options)));
    }

    [Fact]
    public void Tools_require_master_switch()
    {
        var options = new OrgContextOptions { ToolsEnabled = true };
        Assert.NotEmpty(options.Validate(new(options)));
    }
}

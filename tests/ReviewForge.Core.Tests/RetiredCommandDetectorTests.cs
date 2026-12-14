using ReviewForge.Core.Domain;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class RetiredCommandDetectorTests
{
    [Theory]
    [InlineData("/fixit", true)]
    [InlineData("  /FIXIT quote the variable", true)]
    [InlineData("/fixit\tquote the variable", true)]
    [InlineData("/fixitnow", false)]
    [InlineData("/fixit.", false)]
    [InlineData("Please /fixit", false)]
    [InlineData("unrelated comment", false)]
    public void IsFixit_requires_the_command_prefix_boundary(string text, bool expected)
        => Assert.Equal(expected, RetiredCommandDetector.IsFixit(text));
}

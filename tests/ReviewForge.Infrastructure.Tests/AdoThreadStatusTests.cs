using System.Reflection;
using ReviewForge.Core.Domain;
using ReviewForge.Infrastructure.Ado;
using Xunit;
using AdoThreadStatus = Microsoft.TeamFoundation.SourceControl.WebApi.CommentThreadStatus;

namespace ReviewForge.Infrastructure.Tests;

public sealed class AdoThreadStatusTests
{
    [Theory]
    [InlineData(AdoThreadStatus.Unknown, ReviewThreadStatus.Unknown)]
    [InlineData(AdoThreadStatus.Active, ReviewThreadStatus.Active)]
    [InlineData(AdoThreadStatus.Fixed, ReviewThreadStatus.Fixed)]
    [InlineData(AdoThreadStatus.Closed, ReviewThreadStatus.Closed)]
    [InlineData(AdoThreadStatus.Pending, ReviewThreadStatus.Pending)]
    [InlineData(AdoThreadStatus.WontFix, ReviewThreadStatus.WontFix)]
    [InlineData(AdoThreadStatus.ByDesign, ReviewThreadStatus.ByDesign)]
    public void Maps_host_statuses_in_both_directions(AdoThreadStatus host, ReviewThreadStatus domain)
    {
        // Exercise the excluded SDK wrapper without adding a production seam just for its switch.
        var methods = typeof(AdoPullRequestSource).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Where(method => method.Name == "MapStatus").ToArray();
        var read = Assert.Single(methods, method => method.GetParameters()[0].ParameterType == typeof(AdoThreadStatus));
        var write = Assert.Single(methods, method => method.GetParameters()[0].ParameterType == typeof(ReviewThreadStatus));

        Assert.Equal(domain, Assert.IsType<ReviewThreadStatus>(read.Invoke(null, [host])));
        Assert.Equal(host, Assert.IsType<AdoThreadStatus>(write.Invoke(null, [domain])));
    }
}

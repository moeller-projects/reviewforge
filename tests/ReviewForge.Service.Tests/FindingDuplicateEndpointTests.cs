using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class FindingDuplicateEndpointTests
{
    [Fact]
    public async Task Check_and_override_are_authenticated_durable_and_projected_without_approval_or_posts()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        var run = Draft(factory);
        factory.Store.Runs.Add(run);
        factory.Source.Threads.Add(new(7, null, ReviewThreadStatus.Active,
            [new("human", "Colleague", false, "Already reported the crash", DateTimeOffset.UtcNow)]));
        factory.Chat.Reset(ScriptedChatClient.Text("""
            {"assessments":[{"findingId":"one","status":"Duplicate","threadIds":[7],"reason":"Same missing guard"}]}
            """));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Remove(ApiKeyOptions.HeaderName);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/check", new DuplicateCheckRequest(run.HeadSha))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/override", new DuplicateOverrideRequest("one", run.HeadSha))).StatusCode);
        client.DefaultRequestHeaders.Add(ApiKeyOptions.HeaderName, "test-key-1");
        var checkedResponse = await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/check", new DuplicateCheckRequest(run.HeadSha));
        Assert.Equal(HttpStatusCode.OK, checkedResponse.StatusCode);
        Assert.True((await checkedResponse.Content.ReadFromJsonAsync<DuplicateActionResult>(TestContext.Current.CancellationToken))!.Accepted);
        var overrideResponse = await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/override", new DuplicateOverrideRequest("one", run.HeadSha));
        Assert.Equal(HttpStatusCode.OK, overrideResponse.StatusCode);
        var details = await client.GetFromJsonAsync<RunDetailsResponse>($"/reviews/{run.Id}/details", TestContext.Current.CancellationToken);
        var finding = Assert.Single(details!.Findings);
        Assert.Equal(FindingDuplicateStatus.Duplicate, finding.DuplicateAssessment!.Status);
        Assert.Equal([7], finding.DuplicateAssessment.ThreadIds);
        Assert.True(finding.DuplicateOverride);
        Assert.Null(finding.Decision);
        Assert.False(finding.Published);
        var duplicateStore = factory.Services.GetRequiredService<IFindingDuplicateStore>();
        Assert.Equal("header-key", Assert.Single(await duplicateStore.GetOverridesAsync(run.Id, TestContext.Current.CancellationToken)).Actor);
        Assert.Empty(factory.Source.PostedFindings);
        Assert.Empty(factory.Source.Replies);
    }

    [Fact]
    public async Task Endpoints_return_explicit_missing_busy_stale_invalid_and_provider_failure_results()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        var run = Draft(factory);
        factory.Store.Runs.Add(run);
        var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/reviews/{Guid.NewGuid()}/duplicates/check", new DuplicateCheckRequest(run.HeadSha))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/check", new DuplicateCheckRequest("old"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/override", new DuplicateOverrideRequest("unknown", run.HeadSha))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/override", new DuplicateOverrideRequest("one", run.HeadSha))).StatusCode);
        var claims = factory.Services.GetRequiredService<InFlightClaims>();
        var holder = Guid.NewGuid();
        Assert.True(claims.TryClaim(run.Pr, holder, out _));
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/check", new DuplicateCheckRequest(run.HeadSha))).StatusCode);
        claims.Release(run.Pr, holder);
        factory.Source.Threads.Add(new(7, null, ReviewThreadStatus.Active,
            [new("human", "Colleague", false, "Existing concern", DateTimeOffset.UtcNow)]));
        factory.Chat.ThrowOnResponse = new TimeoutException("source unavailable");
        var response = await client.PostAsJsonAsync($"/reviews/{run.Id}/duplicates/check", new DuplicateCheckRequest(run.HeadSha));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("source unavailable", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(factory.Source.PostedFindings);
    }

    private static ReviewRun Draft(ReviewForgeFactory factory)
    {
        var finding = new RichFinding { DedupeKey = "one", RuleId = "bug", Title = "Crash", Severity = "high",
            Category = "bug", Description = "Missing null guard", Anchor = new("a.cs", 3, 3) };
        var now = DateTimeOffset.UtcNow;
        return new(Guid.NewGuid(), new("org", "project", "repo", 1), factory.Source.Pr.SourceCommitSha,
            ReviewKind.Full, now.AddMinutes(-1), now, true,
            [new("one", "bug", "high", "Crash", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            Pipeline: nameof(RunKind.ReviewDraft));
    }
}

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Profiling;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public class ModelProfileEndpointTests
{
    [Theory]
    [InlineData(false, "available")]
    [InlineData(true, "expired")]
    public async Task Terminal_run_returns_historical_profile_unchanged(bool expired, string expectedState)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        factory.Services.GetRequiredService<RunTracker>().Set(id, new("o", "p", "r", 1), RunState.Completed);
        var collector = new ModelProfileCollector(id);
        collector.Begin("Triage", ModelCallProfile.Triage, "openai", "gpt-5").Complete("completed", null);
        await factory.Services.GetRequiredService<IModelProfileStore>().FinalizeModelProfileAsync(collector.Snapshot(),
            now, now.AddDays(expired ? -1 : 30), false, TestContext.Current.CancellationToken);
        var page = await client.GetFromJsonAsync<ModelProfilePage>($"/reviews/{id}/model-calls", TestContext.Current.CancellationToken);
        Assert.Equal(expectedState, page!.State);
        Assert.Equal(expired ? 0 : 1, page.Calls.Count);
    }

    [Fact]
    public async Task Terminal_run_without_profile_reports_profiling_unavailable()
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        factory.Services.GetRequiredService<RunTracker>().Set(id, new("o", "p", "r", 1), RunState.Completed);
        var page = await client.GetFromJsonAsync<ModelProfilePage>($"/reviews/{id}/model-calls", TestContext.Current.CancellationToken);
        Assert.Equal("profiling-unavailable", page!.State);
        Assert.Null(page.ProfileId);
        Assert.Null(page.Aggregate);
        Assert.Empty(page.Calls);
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    [InlineData(RunKind.Resolve)]
    public async Task Model_calls_are_authenticated_terminal_only_and_paginated(RunKind kind)
    {
        await using var factory = new ReviewForgeFactory();
        using var client = factory.CreateClient();
        var tracker = factory.Services.GetRequiredService<RunTracker>();
        var key = new PrKey("o", "p", "r", 1);
        var id = Guid.NewGuid();
        tracker.Set(id, key, RunState.Running, kind: kind);
        factory.Store.ThrowOnModelProfileRead = true;
        var path = $"/reviews/{id}/model-calls?after=0&count=1";
        var page = await client.GetFromJsonAsync<ModelProfilePage>(path, TestContext.Current.CancellationToken);
        Assert.Equal("not-yet-available", page!.State);
        factory.Store.ThrowOnModelProfileRead = false;
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/model-calls", TestContext.Current.CancellationToken)).StatusCode);
        var collector = new ModelProfileCollector(id);
        collector.Begin("Triage", ModelCallProfile.Triage, "openai", "gpt-5").Complete("completed", null);
        using (ModelCallContext.Enter(collector, "TriageComments", ModelCallProfile.Triage))
            collector.BeginActivity("tool", "ReadFile").Complete("completed");
        await factory.Services.GetRequiredService<IModelProfileStore>().FinalizeModelProfileAsync(collector.Snapshot(),
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(30), false, TestContext.Current.CancellationToken);
        tracker.Set(id, key, RunState.Completed, kind: kind);
        page = await client.GetFromJsonAsync<ModelProfilePage>(path, TestContext.Current.CancellationToken);
        Assert.Single(page!.Calls);
        Assert.Equal(1, page.NextSequence);
        var activityPage = await client.GetFromJsonAsync<ModelProfilePage>($"/reviews/{id}/model-calls?after=1&count=1", TestContext.Current.CancellationToken);
        Assert.Equal("ReadFile", Assert.Single(activityPage!.Activities!).ToolName);
        Assert.Empty(activityPage.Calls);
        Assert.Null(activityPage.NextSequence);
        Assert.Equal(1, activityPage.Aggregate!.Activities!["tool"].Observed);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/reviews/{id}/model-calls?after=-1&count=101", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Empty(factory.Source.PostedFindings);
        var skipped = Guid.NewGuid();
        tracker.Set(skipped, key, RunState.Skipped, kind: kind);
        Assert.Equal("skipped-not-recorded", (await client.GetFromJsonAsync<ModelProfilePage>($"/reviews/{skipped}/model-calls", TestContext.Current.CancellationToken))!.State);
        client.DefaultRequestHeaders.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public void Removed_transcript_routes_are_not_mapped()
    {
        using var factory = new ReviewForgeFactory();
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToArray();
        // Positive anchor: proves the route table was actually built before asserting absence.
        Assert.Contains(routes, route => route.Contains("/model-calls", StringComparison.Ordinal));
        Assert.DoesNotContain(routes, route => route.Contains("/transcript", StringComparison.OrdinalIgnoreCase));
    }
}

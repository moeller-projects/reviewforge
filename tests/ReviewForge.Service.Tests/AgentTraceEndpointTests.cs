using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Reasoning;
using ReviewForge.Infrastructure.Filesystem;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class AgentTraceEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ExplicitReadFindsOnlyTheRunsKindAndStageWithoutExposingPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), "rf-trace-api-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var factory = new ReviewForgeFactory().WithoutWorkers().WithAgentTrace(root);
            using var client = factory.CreateClient();
            var run = Guid.NewGuid();
            factory.Services.GetRequiredService<RunTracker>().Set(run, new("o", "p", "r", 1), RunState.Completed, kind: RunKind.ReviewDraft);
            var trace = new AgentTrace(run, Guid.NewGuid(), "ReviewDraft", "ExecuteReasoning", "Full",
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "returned", false, 0, true,
                [new("assistant", [new("text", "retained source")])]);
            var writer = factory.Services.GetRequiredService<FileAgentTraceWriter>();
            await writer.WriteAsync(trace, Ct);
            await writer.WriteAsync(trace with { PassId = Guid.NewGuid(), RunKind = "Resolve", StartedAtUtc = trace.StartedAtUtc.AddMinutes(1),
                EndedAtUtc = trace.EndedAtUtc.AddMinutes(1) }, Ct);
            using var response = await client.GetAsync($"/reviews/{run}/agent-trace/ExecuteReasoning", Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            var body = await response.Content.ReadFromJsonAsync<AgentTraceResponse>(Ct);
            Assert.Equal("available", body!.State);
            Assert.Equal(trace.PassId, body.Trace!.PassId);
            Assert.Equal("retained source", body.Trace.Messages[0].Contents[0].Text);
            Assert.DoesNotContain(root, await response.Content.ReadAsStringAsync(Ct));
            var absent = await client.GetFromJsonAsync<AgentTraceResponse>($"/reviews/{run}/agent-trace/VerifyFindings", Ct);
            Assert.Equal("not-found", absent!.State);
            Assert.Null(absent.Trace);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/reviews/{run}/agent-trace/CompareFindings", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/reviews/{run}/agent-trace/0", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/agent-trace/ExecuteReasoning", Ct)).StatusCode);
            // An unreadable search must fail closed, never expose a partial best match.
            await using (var oversized = File.Create(Path.Combine(root, run.ToString("N"), $"{Guid.NewGuid():N}.json")))
                oversized.SetLength(8 * 1024 * 1024 + 1);
            using var refused = await client.GetAsync($"/reviews/{run}/agent-trace/ExecuteReasoning", Ct);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.True(refused.Headers.CacheControl!.NoStore);
            Assert.DoesNotContain(root, await refused.Content.ReadAsStringAsync(Ct));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DisabledCollectionDoesNotReadTheFilesystem()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        factory.Services.GetRequiredService<RunTracker>().Set(id, new("o", "p", "r", 1), RunState.Completed);
        using var response = await client.GetAsync($"/reviews/{id}/agent-trace/ExecuteReasoning", Ct);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("disabled", (await response.Content.ReadFromJsonAsync<AgentTraceResponse>(Ct))!.State);
    }

    [Fact]
    public async Task TraceReadRequiresAKeyOrValidSessionAndNeverRescuesAnInvalidExplicitKey()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var browser = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });
        browser.DefaultRequestHeaders.Remove(ApiKeyOptions.HeaderName);
        var id = Guid.NewGuid();
        var path = $"/reviews/{id}/agent-trace/ExecuteReasoning";
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(path, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(path + "?api_key=test-key-1", Ct)).StatusCode);
        var html = await browser.GetStringAsync("/dashboard/login", Ct);
        var token = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html)
            .QuerySelector("input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        using var login = await browser.PostAsync("/dashboard/login", new FormUrlEncodedContent(new Dictionary<string, string>
            { ["__RequestVerificationToken"] = token, ["apiKey"] = "test-key-1" }), Ct);
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync(path, Ct)).StatusCode);
        browser.DefaultRequestHeaders.Add(ApiKeyOptions.HeaderName, "wrong-key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(path, Ct)).StatusCode);
    }
}

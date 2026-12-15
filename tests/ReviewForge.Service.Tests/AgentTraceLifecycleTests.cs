using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class AgentTraceLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Local_export_or_export_failure_never_controls_durable_completion(bool failExport)
    {
        var root = Path.Combine(Path.GetTempPath(), "reviewforge-trace-lifecycle-" + Guid.NewGuid().ToString("N"));
        var logs = new List<string>();
        try
        {
            using var factory = new ReviewForgeFactory().WithAgentTrace(root).WithLogCollector(logs);
            factory.Source.ChangedFiles = [new ChangedFile("A.cs", ChangedFileType.Edit)];
            factory.Git.Diff = """
                diff --git a/A.cs b/A.cs
                --- a/A.cs
                +++ b/A.cs
                @@ -1 +1 @@
                -class Before {}
                +class After {}
                """;
            using var host = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            {
                if (failExport)
                {
                    services.RemoveAll<IAgentTraceWriter>();
                    services.AddSingleton<IAgentTraceWriter>(new FakeAgentTraceWriter { ThrowOnWrite = new IOException("private-export-credential") });
                }
            }));
            using var client = host.CreateClient();
            var ct = TestContext.Current.CancellationToken;
            var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/reviews",
                new { org = "o", project = "p", repositoryId = "r", prId = 42 }, ct);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<SubmitReviewResponse>(cancellationToken: ct);
            var tracker = host.Services.GetRequiredService<RunTracker>();
            for (var i = 0; i < 200 && tracker.Get(body!.RunId)?.State is not (RunState.Completed or RunState.Failed); i++)
                await Task.Delay(25, ct);
            Assert.Equal(RunState.Completed, tracker.Get(body!.RunId)!.State);
            Assert.True(factory.Chat.Calls > 0);
            Assert.True(await factory.Store.IsExecutionFinalizedAsync(body.RunId, ct));
            var queue = host.Services.GetRequiredService<IReviewQueue>();
            var key = new PrKey("o", "p", "r", 42);
            for (var i = 0; i < 100 && (await queue.GetPendingAsync([key], ct)).Count > 0; i++) await Task.Delay(10, ct);
            Assert.Empty(await queue.GetPendingAsync([key], ct));
            if (failExport)
            {
                Assert.Contains(logs, entry => entry.Contains("Agent trace export unavailable"));
                Assert.DoesNotContain(logs, entry => entry.Contains("private-export-credential"));
            }
            else
            {
                var directory = Path.Combine(root, body.RunId.ToString("N"));
                var jsonPath = Assert.Single(Directory.GetFiles(directory, "*.json"));
                using var json = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath, ct));
                Assert.Equal("ExecuteReasoning", json.RootElement.GetProperty("stage").GetString());
                Assert.Single(Directory.GetFiles(directory, "*.md"));
                Directory.Delete(directory, true);
                Assert.True(await factory.Store.IsExecutionFinalizedAsync(body.RunId, ct));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}

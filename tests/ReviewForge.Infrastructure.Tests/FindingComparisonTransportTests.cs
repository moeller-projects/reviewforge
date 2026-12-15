using System.Net;
using System.Text;
using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Templates;
using ReviewForge.Infrastructure.Chat;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

[Collection(EnvironmentVariableCollection.Name)]
public sealed class FindingComparisonTransportTests
{
    [Fact]
    public async Task Real_adapter_sends_system_instructions_schema_and_no_tools_without_remote_history()
    {
        var previous = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        Environment.SetEnvironmentVariable("OPENAI_API_KEY", "fixture-key");
        try
        {
            using var handler = new StubHttpMessageHandler(request =>
            {
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
                Assert.Contains("untrusted", body.RootElement.GetProperty("instructions").GetString());
                Assert.False(body.RootElement.GetProperty("store").GetBoolean());
                Assert.Equal("json_schema", body.RootElement.GetProperty("text").GetProperty("format").GetProperty("type").GetString());
                Assert.False(body.RootElement.TryGetProperty("tools", out var tools) && tools.ValueKind == JsonValueKind.Array && tools.GetArrayLength() > 0);
                var verdict = JsonSerializer.Serialize(new { key = "key", status = "Duplicate", threadIds = new[] { 7 }, reason = "Same underlying defect" });
                var response = JsonSerializer.Serialize(new
                {
                    id = "resp_comparison", @object = "response", created_at = 1760000000, status = "completed", model = "gpt-5",
                    output = new[] { new { id = "msg_comparison", type = "message", role = "assistant", status = "completed",
                        content = new[] { new { type = "output_text", text = verdict, annotations = Array.Empty<object>() } } } },
                    usage = new { input_tokens = 20, output_tokens = 10, total_tokens = 30 },
                });
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
            });
            using var factory = new ChatClientFactory(new() { Provider = ChatProviderKind.OpenAi, Models = new() { Full = new() { Model = "gpt-5" } } }, handler);
            var source = new FakePullRequestSource { Threads = [new(7, null, ReviewThreadStatus.Active,
                [new("human", "Reviewer", false, "Missing guard", DateTimeOffset.UtcNow)])] };
            using var ctx = new ReviewContext(new("o", "p", "r", 1), DateTimeOffset.UtcNow)
            {
                Fetch = new() { PullRequest = source.Pr },
                Validation = new() { AcceptedFindings = [new() { DedupeKey = "key", RuleId = "bug", Title = "Crash", Severity = "high", Category = "bug", Description = "Missing guard" }] },
            };
            var stage = new CompareFindingsStage(source, factory, ScribanTextTemplateRenderer.Default);
            await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            Assert.True(ctx.Validation.AcceptedFindings[0].IsDuplicate);
            Assert.Single(handler.Requests);
            Assert.Same(factory.Create(ReviewForge.Core.Ports.ChatTier.Full), factory.Create(ReviewForge.Core.Ports.ChatTier.Fast));
        }
        finally { Environment.SetEnvironmentVariable("OPENAI_API_KEY", previous); }
    }
}

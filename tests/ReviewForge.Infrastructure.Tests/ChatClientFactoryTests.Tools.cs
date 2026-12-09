using System.Text.Json;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Chat;
using Xunit;

namespace ReviewForge.Infrastructure.Tests;

public partial class ChatClientFactoryTests
{
    [Fact]
    public async Task Hosted_tools_map_to_responses_tool_shapes_and_namespace_deferred_tools()
    {
        using var environment = new ResponsesFactoryEnvironment();
        using var handler = new JsonResponseHandler(ResponsePayload("[]"));
        using var factory = environment.CreateFactory(ChatProviderKind.OpenAi, handler);
        var search = new HostedToolSearchTool
        {
            DeferredTools = ["lookup", "docs", "not-registered"],
            Namespace = "research",
            NamespaceDescription = "Research tools",
        };
        var lookup = AIFunctionFactory.Create((string query) => query, "lookup", "Find information");
        var docs = new HostedMcpServerTool("docs", new Uri("https://example.test/mcp"))
        {
            ServerDescription = "Document search",
            Headers = new Dictionary<string, string> { ["X-Api"] = "public" },
            AllowedTools = ["search", "fetch"],
            ApprovalMode = HostedMcpServerToolApprovalMode.RequireSpecific(["delete"], ["search"]),
        };
        var connector = new HostedMcpServerTool("connector", "connector-id")
        {
            Headers = new Dictionary<string, string> { ["Authorization"] = "  bearer   token-value" },
            ApprovalMode = HostedMcpServerToolApprovalMode.NeverRequire,
        };
        var fileSearch = new HostedFileSearchTool
        {
            Inputs = [new HostedVectorStoreContent("vs-1"), new HostedFileContent("file-1")],
            MaximumResultCount = 7,
        };
        var code = new HostedCodeInterpreterTool { Inputs = [new HostedFileContent("code-file")] };
        var image = new HostedImageGenerationTool
        {
            Options = new ImageGenerationOptions { ModelId = "image-model", MediaType = "image/jpeg", StreamingCount = 2 },
        };
        var noDeferred = AIFunctionFactory.Create((string id) => id, "immediate", "Immediate function");
        await factory.Create(ChatTier.Full).GetResponseAsync([new(ChatRole.User, "search")], new ChatOptions
        {
            Tools = [search, lookup, docs, connector, fileSearch, code, image, noDeferred, new UnsupportedTestTool()],
            AllowMultipleToolCalls = false,
        }, TestContext.Current.CancellationToken);

        using var request = JsonDocument.Parse(handler.RequestBody!);
        var tools = request.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "tool_search");
        var nameSpace = Assert.Single(tools, tool => tool.GetProperty("type").GetString() == "namespace");
        Assert.Equal("research", nameSpace.GetProperty("name").GetString());
        Assert.Equal("Research tools", nameSpace.GetProperty("description").GetString());
        var nested = nameSpace.GetProperty("tools").EnumerateArray().ToArray();
        Assert.Contains(nested, tool => tool.GetProperty("type").GetString() == "function" && tool.GetProperty("name").GetString() == "lookup" && tool.GetProperty("defer_loading").GetBoolean());
        Assert.DoesNotContain(nested, tool => tool.TryGetProperty("name", out var name) && name.GetString() == "not-registered");
        Assert.Contains(nested, tool => tool.GetProperty("type").GetString() == "mcp" && tool.GetProperty("server_label").GetString() == "docs");
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "mcp" && tool.GetProperty("server_label").GetString() == "connector");
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "file_search");
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "code_interpreter");
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "image_generation");
        Assert.Contains(tools, tool => tool.GetProperty("type").GetString() == "function" && tool.GetProperty("name").GetString() == "immediate");
        Assert.DoesNotContain(tools, tool => tool.TryGetProperty("name", out var name) && name.GetString() == "unsupported");
        Assert.False(request.RootElement.GetProperty("parallel_tool_calls").GetBoolean());
    }

    [Fact]
    public async Task Tool_mode_none_and_auto_are_mapped_to_responses_choices()
    {
        using var environment = new ResponsesFactoryEnvironment();
        var function = AIFunctionFactory.Create((string query) => query, "lookup", "Find records");
        foreach (var (mode, expected) in new (ChatToolMode Mode, string Expected)[]
                 { (ChatToolMode.None, "none"), (ChatToolMode.Auto, "auto") })
        {
            using var handler = new JsonResponseHandler(ResponsePayload("[]"));
            using var factory = environment.CreateFactory(ChatProviderKind.OpenAi, handler);
            await factory.Create(ChatTier.Full).GetResponseAsync([new(ChatRole.User, "find")],
                new ChatOptions { Tools = [function], ToolMode = mode }, TestContext.Current.CancellationToken);
            using var request = JsonDocument.Parse(handler.RequestBody!);
            Assert.Equal(expected, request.RootElement.GetProperty("tool_choice").GetString());
        }
    }

    private sealed class UnsupportedTestTool : AITool
    {
        public override string Name => "unsupported";
    }
}

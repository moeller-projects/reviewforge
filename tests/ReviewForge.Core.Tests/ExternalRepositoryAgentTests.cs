using Microsoft.Extensions.AI;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Workspaces;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class ExternalRepositoryAgentTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-ext-agent-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(ToolProfile.Review)]
    [InlineData(ToolProfile.Verification)]
    [InlineData(ToolProfile.Triage)]
    [InlineData(ToolProfile.Fix)]
    public async Task All_profiles_have_only_read_only_external_tools_and_shared_context_policy(ToolProfile profile)
    {
        Directory.CreateDirectory(_Root);
        var overridePath = Path.Combine(_Root, "override.md");
        File.WriteAllText(overridePath, "CUSTOM REVIEW INSTRUCTIONS");
        var source = new FakeOrganizationRepositorySource { Inventory = new([
            new("org", "project", "other", "Other", "https://example/other", "refs/heads/main", "external-head")], true) };
        var cache = new ExternalRepositoryCache(source, new FakeGitOps(), new FakeWorkspaceFs(), Path.Combine(_Root, "cache"));
        await cache.RefreshAsync(TestContext.Current.CancellationToken);
        using (var snapshot = cache.Acquire("org", "current", "other")!)
            File.WriteAllText(Path.Combine(snapshot.Root, "code.cs"), "external context");
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("external_repo_list", new Dictionary<string, object?>()),
                ("external_repo_read_file", new Dictionary<string, object?> { ["repositoryId"] = "other", ["path"] = "code.cs" }),
                ("external_repo_grep", new Dictionary<string, object?> { ["repositoryId"] = "other", ["pattern"] = "context" }),
                ("external_repo_grep", new Dictionary<string, object?> { ["pattern"] = "context" })),
            ScriptedChatClient.Text(profile == ToolProfile.Verification ? "[]" : "done"));
        var options = new AgentOptions { PromptOverridePath = overridePath };
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat), options,
            externalRepositories: new ExternalRepositoryTools(cache, new("org", "project", "current", 1), options));
        var request = new AgentRunRequest("inspect", new(), new(), _Root, profile,
            AllowedThreadIds: profile == ToolProfile.Triage ? new HashSet<long> { 1 } : null,
            WritablePaths: profile == ToolProfile.Fix ? new HashSet<string>() : null,
            VerificationOptions: profile == ToolProfile.Verification ? new() : null);
        await agent.RunAsync(request, TestContext.Current.CancellationToken);
        var tools = chat.ReceivedOptions[0]!.Tools!.OfType<AIFunction>().Select(t => t.Name).ToArray();
        Assert.Equal(3, tools.Count(t => t.StartsWith("external_repo_", StringComparison.Ordinal)));
        var grep = chat.ReceivedOptions[0]!.Tools!.OfType<AIFunction>().Single(t => t.Name == "external_repo_grep");
        var required = grep.JsonSchema.GetProperty("required").EnumerateArray().Select(p => p.GetString()).ToArray();
        Assert.Contains("pattern", required);
        Assert.DoesNotContain("repositoryId", required);
        Assert.Contains("supporting context only", chat.ReceivedOptions[0]!.Instructions);
        Assert.Contains("external consumers alone cannot justify", chat.ReceivedOptions[0]!.Instructions);
        if (profile == ToolProfile.Review) Assert.Contains("CUSTOM REVIEW INSTRUCTIONS", chat.ReceivedOptions[0]!.Instructions);
        var results = chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
        Assert.Contains(results, r => r.Result?.ToString()?.Contains("external context") == true);
        Assert.Contains(results, r => r.Result?.ToString()?.Contains("code.cs:1") == true);
        Assert.Contains(results, r => r.Result?.ToString() is { } text
            && text.Contains("\"repositories\"") && text.Contains("code.cs:1"));
        if (profile == ToolProfile.Triage) Assert.DoesNotContain("EditFile", tools);
        Assert.DoesNotContain("external_repo_edit", tools);
    }

    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }
}

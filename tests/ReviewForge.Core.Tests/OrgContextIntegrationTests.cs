using ReviewForge.Core.Domain;
using ReviewForge.Core.OrgContext;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Reasoning;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class OrgContextIntegrationTests : IDisposable
{
    private readonly string _Root = Path.Combine(Path.GetTempPath(), "org-integration-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(_Root)) Directory.Delete(_Root, true); }

    [Fact]
    public async Task Factory_pins_once_and_master_switch_disables_everything()
    {
        var store = new OrgManifestStore(new FakeWorkspaceFs(), _Root);
        using var ctx = new ReviewContext(new("org", "project", "own", 1), DateTimeOffset.UtcNow);
        var disabled = new OrgContextToolFactory(store, new FakeOrgCodeSearch(), new FakeGitOps(), _Root, new());
        Assert.Null(await disabled.CreateAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Null(ctx.OrgManifest);
        await store.SaveAsync(OrgManifest.Empty, TestContext.Current.CancellationToken);
        var enabled = new OrgContextToolFactory(store, new FakeOrgCodeSearch(), new FakeGitOps(), _Root, new() { Enabled = true, ToolsEnabled = true });
        Assert.NotNull(await enabled.CreateAsync(ctx, TestContext.Current.CancellationToken));
        var pinned = ctx.OrgManifest;
        await store.SaveAsync(OrgManifest.Empty, TestContext.Current.CancellationToken);
        await enabled.CreateAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Same(pinned, ctx.OrgManifest);
        Assert.Equal(pinned!.Version, ctx.SnapshotDiagnostics().Context.OrgContext!.ManifestVersion);
    }

    [Fact]
    public void System_guidance_is_opt_in_and_disallows_unqualified_search_and_foreign_findings()
    {
        var plain = SystemPromptComposer.Compose();
        Assert.Equal(plain, SystemPromptComposer.Compose(hasOrgContext: false));
        Assert.DoesNotContain("search_org_code", plain);
        var enabled = SystemPromptComposer.Compose(hasOrgContext: true);
        Assert.Contains("search_org_code", enabled);
        Assert.Contains("never bare `Id`", enabled);
        Assert.Contains("record_uncertainty", enabled);
        Assert.Contains("not necessarily deployed", enabled);
        Assert.DoesNotContain("search_org_code", SystemPromptComposer.ComposeTriage());
        Assert.DoesNotContain("search_org_code", SystemPromptComposer.ComposeFixPass());
    }

    [Theory]
    [InlineData(ToolProfile.Review, true)]
    [InlineData(ToolProfile.Verification, false)]
    [InlineData(ToolProfile.Triage, false)]
    [InlineData(ToolProfile.Fix, false)]
    public async Task Org_tools_registered_only_for_review(ToolProfile profile, bool expected)
    {
        Directory.CreateDirectory(_Root);
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(profile == ToolProfile.Verification ? "[]" : "done"));
        var agent = new NativeReviewAgent(new FakeChatClientFactory(chat));
        var tools = new OrgContextTools(new FakeOrgCodeSearch(), new FakeGitOps(), OrgManifest.Empty, _Root, "own", new(), new());
        var request = new AgentRunRequest("review", new ReviewCollector(), new ContextStore(), _Root, profile,
            AllowedThreadIds: profile == ToolProfile.Triage ? new HashSet<long>() : null,
            WritablePaths: profile == ToolProfile.Fix ? new HashSet<string> { "File.cs" } : null,
            VerificationOptions: profile == ToolProfile.Verification ? new() : null, OrgTools: tools);
        await agent.RunAsync(request, TestContext.Current.CancellationToken);
        var names = chat.ReceivedOptions.First()!.Tools!.Select(t => t.Name).ToArray();
        Assert.Equal(expected, names.Contains("search_org_code"));
        Assert.Equal(expected, names.Contains("read_org_file"));
    }

    [Fact]
    public void Usage_records_only_read_repository_names_in_citations_and_diagnostics()
    {
        var usage = new OrgContextUsage();
        usage.TrySearch(20); usage.AddHit(); usage.AddDropped(); usage.TryRead(40);
        usage.RecordRead(new("id", "Project", "Repo", "main", "abc", null, OrgSyncState.Synced, null));
        usage.CaptureCitations(new ReviewResult { Findings = [], Uncertainties = [], Narrative = new ReviewNarrative { ReviewSummary = "See org:Project/Repo:Contract.cs:1 and org:Unseen/Repo:file:2" } });
        var diagnostic = usage.Snapshot(new(9, DateTimeOffset.UtcNow, []));
        Assert.Equal(["Project/Repo"], diagnostic.ReposCited);
        Assert.Equal(1, diagnostic.Searches);
        Assert.Equal(1, diagnostic.Hits);
        Assert.Equal(1, diagnostic.DroppedAsChanged);
        Assert.Contains("cited Project/Repo", diagnostic.Summary);
    }
}

using Bunit;
using Microsoft.JSInterop;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Dashboard;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class StageAgentTraceViewTests
{
    [Fact]
    public void Viewer_is_browser_only_and_attaches_only_identifiers_to_its_owned_DOM()
    {
        using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        c.JSInterop.SetupModule("./dashboard-agent-trace.js").SetupModule(i => i.Identifier == "attach");
        var runId = Guid.NewGuid();
        var page = c.Render<StageAgentTraceView>(p => p.Add(x => x.RunId, runId)
            .Add(x => x.Stage, "ExecuteReasoning").Add(x => x.RunKind, RunKind.ReviewDraft));
        Assert.Contains("Analyze changes", page.Find("section.stage-agent-trace").GetAttribute("aria-label"));
        Assert.Contains("stay in this browser", page.Markup);
        Assert.Contains("not exact requests", page.Markup);
        Assert.Equal(".json,application/json", page.Find("input[type='file']").GetAttribute("accept"));
        Assert.False(page.Find("input[type='file']").HasAttribute("disabled"));
        Assert.Equal("Choose trace folder", page.Find("[data-trace-connect]").TextContent);
        Assert.Equal("Find latest matching trace", page.Find("[data-trace-find]").TextContent);
        Assert.Equal("Forget trace folder", page.Find("[data-trace-forget]").TextContent);
        Assert.NotNull(page.Find("[data-trace-output]"));
        Assert.NotNull(page.Find("[data-trace-status][role='status']"));
        var attach = Assert.Single(c.JSInterop.Invocations, i => i.Identifier == "attach");
        Assert.Equal(runId.ToString(), attach.Arguments[1]);
        Assert.Equal("ExecuteReasoning", attach.Arguments[2]);
        Assert.Equal("ReviewDraft", attach.Arguments[3]);
    }

    [Theory]
    [InlineData("ExecuteReasoning", true)]
    [InlineData("VerifyFindings", true)]
    [InlineData("TriageComments", true)]
    [InlineData("ApplyFixes", true)]
    [InlineData("CompareFindings", false)]
    [InlineData("FetchPrContext", false)]
    public void Only_agent_stages_offer_a_trace_viewer(string stage, bool visible)
    {
        using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var at = DateTimeOffset.UtcNow;
        var status = new RunStatus(Guid.NewGuid(), new("o", "p", "r", 1), RunState.Completed, null, at) { StartedAt = at };
        var diagnostics = new RunDiagnostics(status.RunId, null, [], [new(stage, at, at.AddSeconds(1), 1000, "completed", null)],
            new(null, null, "unavailable", null, null, null, null, null, null, [], []));
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status).Add(x => x.Diagnostics, diagnostics));
        Assert.Equal(visible ? 1 : 0, page.FindComponents<StageAgentTraceDialog>().Count);
        Assert.Empty(page.FindComponents<StageAgentTraceView>());
        Assert.Empty(page.FindAll("input[type='file']"));
        if (visible)
        {
            var inspector = page.Find("[aria-label='Stage inspector']");
            Assert.NotNull(inspector.QuerySelector(".execution-stage-details"));
            Assert.Equal("View agent trace", inspector.QuerySelector("[data-view-agent-trace]")!.TextContent);
        }
    }

    [Fact]
    public void Stage_and_run_changes_retire_the_previous_viewer_instead_of_showing_another_stages_trace()
    {
        using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var at = DateTimeOffset.UtcNow;
        var status = new RunStatus(Guid.NewGuid(), new("o", "p", "r", 1), RunState.Completed, null, at) { StartedAt = at };
        var diagnostics = new RunDiagnostics(status.RunId, null, [],
            [new("ExecuteReasoning", at, at.AddSeconds(1), 1000, "completed", null),
             new("VerifyFindings", at.AddSeconds(1), at.AddSeconds(2), 1000, "completed", null)],
            new(null, null, "unavailable", null, null, null, null, null, null, [], []));
        var page = c.Render<RunExecutionView>(p => p.Add(x => x.Status, status).Add(x => x.Diagnostics, diagnostics)
            .Add(x => x.SelectedStage, "VerifyFindings"));
        page.Find("[data-view-agent-trace]").Click();
        var first = page.FindComponent<StageAgentTraceDialog>().Instance;
        Assert.Equal("VerifyFindings", page.FindComponent<StageAgentTraceView>().Instance.Stage);
        page.Find("[data-stage-index='0']").Click();
        Assert.NotSame(first, page.FindComponent<StageAgentTraceDialog>().Instance);
        Assert.Empty(page.FindComponents<StageAgentTraceView>());
        Assert.Empty(page.FindAll("dialog"));
        Assert.Contains(c.JSInterop.Invocations, i => i.Identifier == "dispose");
        page.Find("[data-view-agent-trace]").Click();
        Assert.Equal("ExecuteReasoning", page.FindComponent<StageAgentTraceView>().Instance.Stage);
        var second = page.FindComponent<StageAgentTraceDialog>().Instance;
        page.Render(p => p.Add(x => x.Status, status with { RunId = Guid.NewGuid() }));
        Assert.NotSame(second, page.FindComponent<StageAgentTraceDialog>().Instance);
        Assert.Empty(page.FindComponents<StageAgentTraceView>());
        Assert.Empty(page.FindAll("dialog"));
    }

    [Fact]
    public void Trace_button_opens_a_stage_scoped_modal_and_close_retires_its_content()
    {
        using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var controller = c.JSInterop.SetupModule("./dashboard-agent-trace.js").SetupModule(i => i.Identifier == "attach");
        var dialogs = c.JSInterop.SetupModule("./dashboard-dialog.js");
        var runId = Guid.NewGuid();
        var page = c.Render<StageAgentTraceDialog>(p => p.Add(x => x.RunId, runId)
            .Add(x => x.Stage, "ExecuteReasoning").Add(x => x.RunKind, RunKind.ReviewDraft));
        var trigger = page.Find("[data-view-agent-trace]");
        Assert.Equal("dialog", trigger.GetAttribute("aria-haspopup"));
        Assert.Empty(page.FindComponents<StageAgentTraceView>());
        trigger.Click();
        Assert.Equal("Agent trace · Analyze changes", page.Find("dialog").GetAttribute("aria-label"));
        Assert.Equal("off", page.Find("dialog").GetAttribute("aria-live"));
        Assert.Contains("Analyze changes", page.Find("dialog h2").TextContent);
        Assert.Contains(runId.ToString(), page.Find("dialog").TextContent);
        var viewer = page.FindComponent<StageAgentTraceView>().Instance;
        Assert.Equal(runId, viewer.RunId);
        Assert.Equal("ExecuteReasoning", viewer.Stage);
        Assert.Equal(RunKind.ReviewDraft, viewer.RunKind);
        Assert.Equal(trigger.Id, dialogs.Invocations["open"].Single().Arguments[1]);
        Assert.NotNull(page.Find("dialog input[type='file']"));
        page.Find("[data-dialog-cancel]").Click();
        Assert.Empty(page.FindAll("dialog"));
        Assert.Empty(page.FindComponents<StageAgentTraceView>());
        Assert.Contains(dialogs.Invocations, i => i.Identifier == "close");
        Assert.Contains(controller.Invocations, i => i.Identifier == "dispose");
        page.Find("[data-view-agent-trace]").Click();
        Assert.NotSame(viewer, page.FindComponent<StageAgentTraceView>().Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Initialization_failure_is_safe_and_does_not_expose_exception_content(bool disconnected)
    {
        using var c = new BunitContext();
        var module = c.JSInterop.SetupModule("./dashboard-agent-trace.js");
        module.SetupModule(invocation => invocation.Identifier == "attach");
        module.TryGetInvokeHandler<IJSObjectReference>("attach")!.SetException<Exception>(
            disconnected ? new JSDisconnectedException("private error") : new JSException("private error"));
        var page = c.Render<StageAgentTraceView>(p => p.Add(x => x.RunId, Guid.NewGuid())
            .Add(x => x.Stage, "ExecuteReasoning").Add(x => x.RunKind, RunKind.Review));
        Assert.Single(module.Invocations, invocation => invocation.Identifier == "attach");
        Assert.True(page.Find("input[type='file']").HasAttribute("disabled"));
        Assert.DoesNotContain("private error", page.Markup);
        if (!disconnected) Assert.Contains("Local trace viewer unavailable", page.Markup);
    }

    [Fact]
    public async Task Disposal_releases_the_browser_controller()
    {
        using var c = new BunitContext();
        c.JSInterop.Mode = JSRuntimeMode.Loose;
        var controller = c.JSInterop.SetupModule("./dashboard-agent-trace.js").SetupModule(i => i.Identifier == "attach");
        var page = c.Render<StageAgentTraceView>(p => p.Add(x => x.RunId, Guid.NewGuid())
            .Add(x => x.Stage, "ExecuteReasoning").Add(x => x.RunKind, RunKind.Review));
        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask());
        await page.InvokeAsync(() => page.Instance.DisposeAsync().AsTask());
        Assert.Single(controller.Invocations, i => i.Identifier == "dispose");
    }
}

using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Service.Components.Pages;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class StartReviewPageTests
{
    private static DashboardResponse Inventory(bool draftPr = false)
    {
        var source = new FakePullRequestSource();
        var row = new DashboardRow(new(new(new("org", "project", "repo", 42), source.Pr with { IsDraft = draftPr },
            "main", "creator", "Author"), "Repository", "https://example.com/pr"), false, true);
        var second = row with { PullRequest = row.PullRequest with { Candidate = row.PullRequest.Candidate with
            { Key = row.PullRequest.Candidate.Key with { PrId = 43 } } } };
        return new(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, [], [row, second]);
    }

    private static BunitContext Context(bool capability = true, int inventoryStatus = 200,
        int capabilityStatus = 200, DashboardResponse? inventory = null, string? mode = null)
    {
        var context = new BunitContext();
        context.Services.AddScoped<DashboardConfirmation>();
        context.Services.AddScoped<DashboardBrowserClient>();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var module = context.JSInterop.SetupModule("./dashboard-http.js");
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[2], "/reviews/dashboard"))
            .SetResult(new(inventoryStatus, JsonSerializer.SerializeToElement(inventory ?? Inventory())));
        module.Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[2], "/reviews/drafts/capability"))
            .SetResult(new(capabilityStatus, JsonSerializer.SerializeToElement(new DraftCapabilityResponse(capability, capability ? null : "verification-disabled"))));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard/start" + (mode is null ? "" : "?mode=" + mode));
        return context;
    }

    private static IRenderedComponent<StartReview> RenderReady(BunitContext context)
    {
        var page = context.Render<StartReview>();
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("button.draft-pr-choice").Count));
        return page;
    }

    private static void SelectFirst(IRenderedComponent<StartReview> page) => page.FindAll("button.draft-pr-choice")[0].Click();
    private static void Mode(IRenderedComponent<StartReview> page, string mode) => page.Find($"input[value='{mode}']").Change(true);
    private static IEnumerable<JSRuntimeInvocation> Posts(BunitContext context)
        => context.JSInterop.Invocations.Where(i => i.Identifier == "send" && Equals(i.Arguments[1], "POST"));

    [Fact]
    public async Task Start_layout_separates_pr_selection_from_settings_and_rerun()
    {
        await using var context = Context();
        var page = RenderReady(context);
        Assert.Equal("false", page.Find("main").GetAttribute("aria-busy"));
        Assert.Single(page.FindAll(".start-review-layout > .draft-pr-picker"));
        Assert.Single(page.FindAll(".start-review-layout > .review-setup"));
        Assert.Single(page.FindAll(".review-setup input[value='draft']"));
        Assert.Single(page.FindAll(".review-setup [data-enqueue]"));
        SelectFirst(page);
        Assert.False(page.Find(".review-rerun").HasAttribute("open"));
        Assert.NotNull(page.Find(".review-selection"));
    }

    [Fact]
    public async Task Selection_and_mode_are_inert_and_draft_requires_final_enqueue()
    {
        await using var context = Context(inventory: Inventory(draftPr: true));
        var id = Guid.NewGuid();
        context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[2], "/reviews/drafts"))
            .SetResult(new(202, JsonSerializer.SerializeToElement(new SubmitReviewResponse(id, $"/reviews/{id}"))));
        var page = RenderReady(context);
        Assert.Contains("Start review", page.Markup);
        Assert.True(page.Find("input[value='draft']").HasAttribute("checked"));
        Assert.Null(page.Find("input[value='normal']").Closest("details"));
        Assert.True(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.NotNull(page.Find("input[data-queue-search]"));
        SelectFirst(page);
        Mode(page, "normal");
        Mode(page, "draft");
        Assert.Empty(Posts(context));
        page.Find("button[data-enqueue]").Click();

        page.WaitForAssertion(() => Assert.EndsWith($"/dashboard/runs/{id}", context.Services.GetRequiredService<NavigationManager>().Uri));
        var submission = Assert.Single(Posts(context));
        Assert.Equal("/reviews/drafts", submission.Arguments[2]);
        var request = Assert.IsType<SubmitReviewRequest>(submission.Arguments[3]);
        Assert.False(request.ForceReview);
        Assert.Equal(42, request.PrId);
    }

    [Fact]
    public async Task Normal_confirmation_cancel_then_accept_is_nonforce_and_freezes_choices()
    {
        await using var context = Context();
        var page = RenderReady(context);
        SelectFirst(page);
        Mode(page, "normal");
        var confirmation = context.Services.GetRequiredService<DashboardConfirmation>();
        page.Find("button[data-enqueue]").Click();
        page.WaitForAssertion(() => Assert.Contains("publish", confirmation.Prompt));
        Assert.Empty(Posts(context));
        Assert.True(page.Find("input[value='draft']").HasAttribute("disabled"));
        Assert.All(page.FindAll("button.draft-pr-choice"), button => Assert.True(button.HasAttribute("disabled")));
        Mode(page, "draft");
        page.FindAll("button.draft-pr-choice")[1].Click();
        page.Find("button[data-enqueue]").Click();
        Assert.True(page.Find("input[value='normal']").HasAttribute("checked"));
        await page.InvokeAsync(() => confirmation.Complete(false));
        page.WaitForAssertion(() => Assert.False(page.Find("button[data-enqueue]").HasAttribute("disabled")));
        Assert.Empty(Posts(context));

        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var post = context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i =>
            {
                if (!Equals(i.Arguments[2], "/reviews")) return false;
                submitted.TrySetResult();
                return true;
            });
        page.Find("button[data-enqueue]").Click();
        await page.InvokeAsync(() => confirmation.Complete(true));
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
        Assert.Single(Posts(context));
        var request = Assert.IsType<SubmitReviewRequest>(Assert.Single(Posts(context)).Arguments[3]);
        Assert.Equal(42, request.PrId);
        Assert.False(request.ForceReview);
        // Keep lookup and dispatch together while the confirmation continuation can re-render.
        await page.InvokeAsync(() =>
        {
            // Stale events must not change the frozen choice or send another mode's request.
            Mode(page, "draft");
            page.FindAll("button.draft-pr-choice")[1].Click();
            page.Find("button[data-enqueue]").Click();
            page.Find("button[aria-label='Rerun review']").Click();
            Assert.True(page.Find("input[value='normal']").HasAttribute("checked"));
            Assert.Single(Posts(context));
        });
        var accepted = Guid.NewGuid();
        post.SetResult(new(202, JsonSerializer.SerializeToElement(new SubmitReviewResponse(accepted, $"/reviews/{accepted}"))));
        page.WaitForAssertion(() => Assert.EndsWith($"/dashboard/runs/{accepted}", context.Services.GetRequiredService<NavigationManager>().Uri));
        Assert.True(page.Find("button[data-enqueue]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Pending_draft_locks_normal_rerun_refresh_and_selection_until_actual_acceptance()
    {
        await using var context = Context();
        var page = RenderReady(context);
        SelectFirst(page);
        var post = context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[2], "/reviews/drafts"));
        page.Find("button[data-enqueue]").Click();
        page.WaitForAssertion(() => Assert.Single(Posts(context)));
        Assert.True(page.Find("input[value='normal']").HasAttribute("disabled"));
        Assert.True(page.Find("button[aria-label='Rerun review']").HasAttribute("disabled"));
        await page.InvokeAsync(() =>
        {
            Mode(page, "normal");
            page.FindAll("button.draft-pr-choice")[1].Click();
            page.Find("button[data-enqueue]").Click();
            page.Find("button[aria-label='Rerun review']").Click();
            page.Find("header button").Click();
        });
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("/dashboard/start?mode=normal");
        Assert.True(page.Find("input[value='draft']").HasAttribute("checked"));
        Assert.Single(Posts(context));
        Assert.Equal(42, Assert.IsType<SubmitReviewRequest>(Assert.Single(Posts(context)).Arguments[3]).PrId);
        Assert.Null(context.Services.GetRequiredService<DashboardConfirmation>().Prompt);
        var id = Guid.NewGuid();
        post.SetResult(new(202, JsonSerializer.SerializeToElement(new SubmitReviewResponse(id, $"/reviews/{id}"))));
        page.WaitForAssertion(() => Assert.EndsWith($"/dashboard/runs/{id}", context.Services.GetRequiredService<NavigationManager>().Uri));
        Assert.True(page.Find("button[aria-label='Rerun review']").HasAttribute("disabled"));
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 503)]
    [InlineData(true, 0)]
    public async Task Draft_capability_failure_does_not_block_normal(bool capability, int status)
    {
        await using var context = Context(capability: capability, capabilityStatus: status);
        var page = RenderReady(context);
        SelectFirst(page);
        Assert.True(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.Contains("draft", page.Find("[data-draft-availability]").TextContent, StringComparison.OrdinalIgnoreCase);
        Mode(page, "normal");
        Assert.False(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        page.Find("button[data-enqueue]").Click();
        Assert.NotNull(context.Services.GetRequiredService<DashboardConfirmation>().Prompt);
        Assert.Empty(Posts(context));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    public async Task Capability_auth_failure_blocks_both_modes(int status)
    {
        await using var context = Context(capabilityStatus: status);
        var page = RenderReady(context);
        page.WaitForAssertion(() => Assert.Contains("Session expired", page.Markup));
        Mode(page, "normal");
        Assert.True(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.Empty(Posts(context));
    }

    [Fact]
    public async Task Inventory_auth_failure_never_offers_prs()
    {
        await using var context = Context(inventoryStatus: 401);
        var page = context.Render<StartReview>();
        page.WaitForAssertion(() => Assert.Contains("Session expired", page.Markup));
        Assert.Empty(page.FindAll("button.draft-pr-choice"));
    }

    [Theory]
    [InlineData("normal", "normal")]
    [InlineData("draft", "draft")]
    [InlineData("unexpected", "draft")]
    public async Task Query_mode_only_preselects_safely(string query, string selected)
    {
        await using var context = Context(mode: query);
        var page = RenderReady(context);
        Assert.True(page.Find($"input[value='{selected}']").HasAttribute("checked"));
        Assert.Empty(Posts(context));
    }

    [Fact]
    public async Task Rerun_is_separately_confirmed_forced_and_blocks_other_modes()
    {
        await using var context = Context();
        var page = RenderReady(context);
        SelectFirst(page);
        var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var post = context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i =>
            {
                if (!Equals(i.Arguments[2], "/reviews")) return false;
                submitted.TrySetResult();
                return true;
            });
        page.Find("button[aria-label='Rerun review']").Click();
        var confirmation = context.Services.GetRequiredService<DashboardConfirmation>();
        Assert.Contains("already reviewed", confirmation.Prompt);
        Assert.True(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.True(page.Find("input[value='normal']").HasAttribute("disabled"));
        Mode(page, "normal");
        page.Find("button[data-enqueue]").Click();
        Assert.Empty(Posts(context));
        await page.InvokeAsync(() => confirmation.Complete(true));
        await submitted.Task.WaitAsync(TimeSpan.FromSeconds(5), Xunit.TestContext.Current.CancellationToken);
        Assert.Single(Posts(context));
        Assert.True(Assert.IsType<SubmitReviewRequest>(Assert.Single(Posts(context)).Arguments[3]).ForceReview);
        var id = Guid.NewGuid();
        post.SetResult(new(202, JsonSerializer.SerializeToElement(new SubmitReviewResponse(id, $"/reviews/{id}"))));
        page.WaitForAssertion(() => Assert.EndsWith($"/dashboard/runs/{id}", context.Services.GetRequiredService<NavigationManager>().Uri));
    }

    [Theory]
    [InlineData("draft", 0)]
    [InlineData("normal", 0)]
    [InlineData("draft", 202)]
    [InlineData("normal", 202)]
    public async Task Ambiguous_submission_is_not_automatically_retried(string mode, int status)
    {
        await using var context = Context(mode: mode);
        context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[1], "POST"))
            .SetResult(new(status, null));
        var page = RenderReady(context);
        SelectFirst(page);
        page.Find("button[data-enqueue]").Click();
        if (mode == "normal") await page.InvokeAsync(() => context.Services.GetRequiredService<DashboardConfirmation>().Complete(true));
        page.WaitForAssertion(() => Assert.Contains("may have reached the server", page.Markup));
        Assert.Single(Posts(context));
        Assert.Contains("/dashboard", page.Find("[role='alert'] a").GetAttribute("href"));
    }

    [Theory]
    [InlineData("draft")]
    [InlineData("normal")]
    public async Task Same_head_or_unknown_rerun_availability_does_not_become_a_forced_enqueue(string mode)
    {
        var inventory = Inventory();
        var row = inventory.Rows[0] with { CurrentHeadReviewed = true, CanRerun = null };
        await using var context = Context(mode: mode, inventory: inventory with { Rows = [row, inventory.Rows[1]] });
        var page = RenderReady(context);
        SelectFirst(page);
        Assert.False(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.True(page.Find("button[aria-label='Rerun review']").HasAttribute("disabled"));
        Assert.Empty(Posts(context));
    }

    [Theory]
    [InlineData(409, "already in flight")]
    [InlineData(400, "invalid")]
    [InlineData(429, "Too many requests")]
    [InlineData(503, "unavailable")]
    [InlineData(401, "Session expired")]
    [InlineData(403, "Session expired")]
    public async Task Submission_outcomes_preserve_safe_feedback_and_auth_lock(int status, string message)
    {
        await using var context = Context();
        context.JSInterop.TryGetModuleJSInterop("import", "./dashboard-http.js")!
            .Setup<DashboardBrowserClient.BrowserHttpResponse>("send", i => Equals(i.Arguments[1], "POST"))
            .SetResult(new(status, null));
        var page = RenderReady(context);
        SelectFirst(page);
        page.Find("button[data-enqueue]").Click();
        page.WaitForAssertion(() => Assert.Contains(message, page.Find("[role='alert']").TextContent));
        Assert.Single(Posts(context));
        Assert.Equal(status is 401 or 403, page.Find("button[data-enqueue]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Disposing_pending_normal_confirmation_never_submits()
    {
        await using var context = Context(mode: "normal");
        var page = RenderReady(context);
        SelectFirst(page);
        page.Find("button[data-enqueue]").Click();
        var confirmation = context.Services.GetRequiredService<DashboardConfirmation>();
        Assert.NotNull(confirmation.Prompt);
        await context.DisposeComponentsAsync();
        confirmation.Complete(true);
        Assert.Null(confirmation.Prompt);
        Assert.Empty(Posts(context));
    }

    [Fact]
    public async Task Normal_draft_pr_skip_is_explained_without_weakening_server_gates()
    {
        await using var context = Context(inventory: Inventory(draftPr: true));
        var page = RenderReady(context);
        SelectFirst(page);
        Mode(page, "normal");
        Assert.Contains("Draft PR", page.Find("[data-submission-reason]").TextContent);
        Assert.False(page.Find("button[data-enqueue]").HasAttribute("disabled"));
        Assert.Contains("skip", page.Find("[data-submission-reason]").TextContent, StringComparison.OrdinalIgnoreCase);
        Mode(page, "draft");
        Assert.False(page.Find("button[data-enqueue]").HasAttribute("disabled"));
    }
}

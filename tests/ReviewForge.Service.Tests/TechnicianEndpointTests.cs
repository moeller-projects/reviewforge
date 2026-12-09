using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ReviewForge.Core.Domain;
using ReviewForge.Testing;
using ReviewForge.Core.Ports;
using Xunit;

namespace ReviewForge.Service.Tests;

[Collection("ReviewForge service host")]
public sealed class TechnicianEndpointTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Batch_endpoint_returns_typed_partial_outcomes_without_host_writes(RunKind kind)
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers(); using var client = factory.CreateClient();
        var runId = Guid.NewGuid(); var store = factory.Services.GetRequiredService<IFindingStore>();
        await store.SaveRunAsync(new(runId, new("o", "p", "r", 2), "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new StoredFinding("id", "r", "high", "title", null, null, null, FindingJson: "{}")], Pipeline: kind.ToString()), Ct);
        var path = $"/reviews/{runId}/decisions/batch";
        var request = new BatchFindingDecisionRequest("head", [new("id", 0, FindingDecisionState.Rejected, "reason"), new("foreign", 0, FindingDecisionState.Approved, null)]);
        var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<BatchFindingDecisionResponse>(Ct))!;
        Assert.Equal(BatchFindingDecisionStatus.Saved, result.Items[0].Status); Assert.Equal("header-key", result.Items[0].Decision!.Actor);
        Assert.Equal(BatchFindingDecisionStatus.Invalid, result.Items[1].Status);
        Assert.Equal(HttpStatusCode.Conflict, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request with { HeadSha = "wrong" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request with { Selections = [] }, Ct)).StatusCode);
        Assert.Empty(factory.Source.PostedFindings);
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Comparison_endpoint_checks_head_and_uses_submit_rate_limit_without_host_writes(RunKind kind)
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers().WithSubmitLimit(2, 600);
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        await factory.Services.GetRequiredService<IFindingStore>().SaveRunAsync(new(id, new("o", "p", "r", 2), "head-sha", ReviewKind.Full,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, [], Pipeline: kind.ToString()), Ct);
        var path = $"/reviews/{id}/compare";
        Assert.Equal(HttpStatusCode.Conflict, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, new CompareDraftRequest("wrong"), Ct)).StatusCode);
        var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, new CompareDraftRequest("head-sha"), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await response.Content.ReadFromJsonAsync<CompareDraftResult>(Ct))!.ComparedCount);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, new CompareDraftRequest("head-sha"), Ct)).StatusCode);
        Assert.Null(factory.Services.GetService<ReviewForge.Core.Pipeline.Stages.CompareFindingsStage>());
        Assert.Empty(factory.Source.PostedFindings);
        Assert.Empty(factory.Source.Replies);
    }

    [Fact]
    public async Task Batch_endpoint_uses_submit_rate_limit()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers().WithSubmitLimit(1, 600); using var client = factory.CreateClient();
        var path = $"/reviews/{Guid.NewGuid()}/decisions/batch"; var request = new BatchFindingDecisionRequest("head", [new("id", 0, FindingDecisionState.Pending, null)]);
        Assert.Equal(HttpStatusCode.NotFound, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct)).StatusCode);
    }

    [Fact]
    public async Task Disabled_verifier_disables_capability_and_rejects_draft_without_enqueue()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers().WithFindingVerification(false);
        using var client = factory.CreateClient();
        var capability = await client.GetFromJsonAsync<DraftCapabilityResponse>("/reviews/drafts/capability", Ct);
        Assert.False(capability!.Available);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await HttpClientJsonExtensions.PostAsJsonAsync(client, "/reviews/drafts", new SubmitReviewRequest("o", "p", "r", 1), Ct)).StatusCode);
        Assert.Equal(0, factory.Services.GetRequiredService<IReviewQueue>().ApproximateDepth);
    }

    [Fact]
    public async Task Draft_submission_status_details_and_decisions_use_safe_wire_contracts()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers().WithFindingVerification(true);
        using var client = factory.CreateClient();
        var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, "/reviews/drafts", new SubmitReviewRequest("o", "p", "r", 1), Ct);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var submitted = (await response.Content.ReadFromJsonAsync<SubmitReviewResponse>(Ct))!;
        var queued = (await client.GetFromJsonAsync<RunDetailsResponse>($"/reviews/{submitted.RunId}/details", Ct))!;
        Assert.Equal(RunState.Queued, queued.Status.State);
        Assert.False(queued.ObservationsAvailable);
        Assert.Null(queued.Counts);
        var store = factory.Services.GetRequiredService<IFindingStore>();
        var finding = new RichFinding { RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" };
        var observation = FindingObservation.Create(finding) with { Validation = FindingValidationStatus.Rejected, ValidationReason = "invalid-anchor" };
        var id = Guid.NewGuid();
        await store.SaveRunAsync(new(id, new("o", "p", "r", 2), "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, [], Pipeline: "ReviewDraft", FindingObservations: [observation]), Ct);
        var details = (await client.GetFromJsonAsync<RunDetailsResponse>($"/reviews/{id}/details", Ct))!;
        var candidate = Assert.Single(details.Findings);
        Assert.Equal(observation.Id.ToString("N"), candidate.FindingId);
        Assert.NotNull(candidate.Candidate);
        Assert.Null(candidate.AcceptedFinding);
        Assert.Equal(1, details.Counts!.Rejected);
        var request = new SetFindingDecisionRequest(candidate.FindingId, "head", FindingDecisionState.Rejected, "not applicable", 0);
        var saved = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", request, Ct);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var decision = (await saved.Content.ReadFromJsonAsync<FindingDecisionResponse>(Ct))!;
        Assert.Equal("header-key", decision.Decision!.Actor);
        Assert.Equal(1, decision.CurrentVersion);
        var conflict = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", request, Ct);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(1, (await conflict.Content.ReadFromJsonAsync<FindingDecisionResponse>(Ct))!.CurrentVersion);
        var invalid = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", request with { Reason = null, ExpectedVersion = 1 }, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(FindingDecisionStatus.InvalidDecision, (await invalid.Content.ReadFromJsonAsync<FindingDecisionResponse>(Ct))!.Status);
        var reread = (await client.GetFromJsonAsync<RunDetailsResponse>($"/reviews/{id}/details", Ct))!;
        Assert.Equal("not applicable", Assert.Single(reread.Findings).Decision!.Reason);
        Assert.Equal(HttpStatusCode.BadRequest, (await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", request with { HeadSha = "wrong" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", request with { FindingId = "other" }, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/details", Ct)).StatusCode);
    }

    [Fact]
    public async Task History_is_bounded_member_checked_and_exposes_only_safe_actor_semantics()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IFindingStore>();
        var id = Guid.NewGuid();
        var f = new RichFinding { RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key" };
        var o = FindingObservation.Create(f);
        await store.SaveRunAsync(new(id, new("o", "p", "r", 2), "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true, [], Pipeline: "ReviewDraft", FindingObservations: [o]), Ct);
        var key = o.Id.ToString("N");
        await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", new SetFindingDecisionRequest(key, "head", FindingDecisionState.Rejected, "reason", 0), Ct);
        var history = (await client.GetFromJsonAsync<FindingDecisionHistoryResponse>($"/reviews/{id}/decisions/history?findingId={key}", Ct))!;
        Assert.Equal("reason", Assert.Single(history.Events).Reason);
        Assert.Equal("header-key", history.Events[0].Actor);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{id}/decisions/history?findingId=other", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/reviews/{Guid.NewGuid()}/decisions/history?findingId={key}", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/reviews/{id}/decisions/history?findingId=", Ct)).StatusCode);
    }

    [Fact]
    public async Task Publication_uses_submission_rate_limit()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers().WithSubmitLimit(1, 600);
        using var client = factory.CreateClient();
        var path = $"/reviews/{Guid.NewGuid()}/publish";
        var request = new PublishSelectedDraftRequest("head", []);
        Assert.Equal(HttpStatusCode.BadRequest, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct)).StatusCode);
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Explicit_publication_rejects_missing_selection_and_returns_safe_conflicts(RunKind kind)
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        var pr = new PrKey("o", "p", "r", 4);
        factory.Source.Pr = factory.Source.Pr with { Id = pr.PrId };
        var store = factory.Services.GetRequiredService<IFindingStore>();
        var f = new RichFinding { RuleId = "r", Title = "title", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key", Anchor = new("code.cs", 1, 1) };
        var observation = FindingEvidence.Model(f);
        var findingId = observation.Id.ToString("N");
        await store.SaveRunAsync(new(id, pr, "head-sha", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new("key", "r", "high", "title", null, null, null, FindingJson: JsonSerializer.Serialize(f, new JsonSerializerOptions(JsonSerializerDefaults.Web)))], Pipeline: kind.ToString(), FindingObservations: [observation]), Ct);
        var path = $"/reviews/{id}/publish";
        foreach (var request in new[] { new PublishSelectedDraftRequest("head-sha", null), new PublishSelectedDraftRequest("head-sha", []) })
        {
            var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, request, Ct);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("selection-required", (await response.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!.ErrorCode);
        }
        var selected = new PublishSelectedDraftRequest("head-sha", [new(findingId, 1)]);
        var unapproved = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, selected, Ct);
        Assert.Equal(HttpStatusCode.Conflict, unapproved.StatusCode);
        Assert.Equal("approval-conflict", (await unapproved.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!.ErrorCode);
        await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{id}/decisions", new SetFindingDecisionRequest(findingId, "head-sha", FindingDecisionState.Approved, null, 0), Ct);
        var claims = factory.Services.GetRequiredService<InFlightClaims>();
        var claim = Guid.NewGuid();
        Assert.True(claims.TryClaim(pr, claim, out _));
        var busy = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, selected, Ct);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.DoesNotContain(claim.ToString(), await busy.Content.ReadAsStringAsync(Ct));
        claims.Release(pr, claim);
        var posted = await HttpClientJsonExtensions.PostAsJsonAsync(client, path, selected, Ct);
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        Assert.Equal(1, (await posted.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!.PostedCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Configured_publication_routes_use_frozen_core_operations_and_read_only_recovery(bool update)
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var runId = Guid.NewGuid();
        var pr = new PrKey("o", "p", "r", 9);
        factory.Source.Pr = factory.Source.Pr with { Id = pr.PrId };
        var finding = new RichFinding { RuleId = "bug", Title = "Issue", Severity = "high", Category = "bug", Description = "claim", DedupeKey = "key", Anchor = new("code.cs", 1, 1) };
        var observation = FindingEvidence.Model(finding);
        var id = observation.Id.ToString("N");
        await factory.Store.SaveRunAsync(new(runId, pr, "head-sha", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new("key", "bug", "high", "Issue", "code.cs", 1, null, FindingJson: JsonSerializer.Serialize(finding, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            Pipeline: "ReviewDraft", FindingObservations: [observation]), Ct);
        var approved = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{runId}/decisions",
            new SetFindingDecisionRequest(id, "head-sha", FindingDecisionState.Approved, null, 0), Ct);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        if (update)
        {
            var original = new ReviewThread(7, "key", ReviewThreadStatus.Active,
                [new(factory.Source.User.Id, "bot", true, "old finding", DateTimeOffset.UtcNow)], new("old.cs", 2, 2));
            factory.Source.Threads = [original];
            factory.Chat.Reset(ScriptedChatClient.Text("""{"key":"key","status":"NoMatch","threadIds":[],"reason":"New impact"}"""));
            factory.Store.AfterFindingIntentCreated = () => factory.Source.Threads = [original with { Status = ReviewThreadStatus.Closed }, original with { Id = 99 }];
        }
        else factory.Source.AfterPost = () => throw new IOException("transport disconnected");
        var request = new PublishSelectedDraftRequest("head-sha", [new(id, 1)]);
        var response = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{runId}/publish", request, Ct);
        var outcome = (await response.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!;
        Assert.False(outcome.Accepted);
        var row = factory.Store.Runs.Single().Findings[0];
        Assert.NotNull(row.PublicationIntent);
        Assert.Equal(update ? 7 : null, row.PublicationIntent.Target.ExistingThreadId);
        Assert.Empty(factory.Source.Replies);
        if (update)
        {
            Assert.Empty(factory.Source.PostedFindings);
            Assert.Equal("target-changed", row.PublicationRetiredReason);
            var retired = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{runId}/reconcile", new ReconcileDraftRequest([id]), Ct);
            var result = (await retired.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!;
            Assert.Equal("publication-retired", result.ErrorCode);
            Assert.Equal(1, result.NotAttemptedCount);
            Assert.Empty(factory.Source.Replies);
        }
        else
        {
            Assert.Single(factory.Source.PostedFindings);
            factory.Source.Pr = factory.Source.Pr with { SourceCommitSha = "moved" };
            factory.Source.Threads = [new(80, "key", ReviewThreadStatus.Active,
                [new(factory.Source.User.Id, "bot", true, row.PublicationIntent.Target.NewBody, DateTimeOffset.UtcNow)], row.PublicationIntent.Target.NewAnchor)];
            var recovered = await HttpClientJsonExtensions.PostAsJsonAsync(client, $"/reviews/{runId}/reconcile", new ReconcileDraftRequest([id]), Ct);
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
            Assert.Equal(1, (await recovered.Content.ReadFromJsonAsync<PublishSelectedDraftResult>(Ct))!.AlreadyPostedCount);
            Assert.True(factory.Store.Runs.Single().FindingObservations![0].NewlyPosted);
            Assert.Single(factory.Source.PostedFindings);
        }
        Assert.Empty(factory.Source.StatusChanges);
        Assert.Empty(factory.Source.Votes);
    }

    [Fact]
    public async Task Legacy_payload_is_unavailable_and_failed_status_does_not_leak_detail()
    {
        using var factory = new ReviewForgeFactory().WithoutWorkers();
        using var client = factory.CreateClient();
        var id = Guid.NewGuid();
        var pr = new PrKey("o", "p", "r", 1);
        await factory.Services.GetRequiredService<IFindingStore>().SaveRunAsync(new(id, pr, "head", ReviewKind.Full,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, false, [new("legacy", "r", "high", "title", null, null, null)]), Ct);
        var tracker = factory.Services.GetRequiredService<RunTracker>();
        tracker.Register(new(id, pr, DateTimeOffset.UtcNow));
        tracker.Set(id, pr, RunState.Failed, "SECRET_EXCEPTION /private/path");
        foreach (var suffix in new[] { "", "/details" })
        {
            var text = await client.GetStringAsync($"/reviews/{id}{suffix}", Ct);
            Assert.DoesNotContain("SECRET_EXCEPTION", text);
            Assert.DoesNotContain("/private/path", text);
        }
        var details = (await client.GetFromJsonAsync<RunDetailsResponse>($"/reviews/{id}/details", Ct))!;
        Assert.False(details.ObservationsAvailable);
        Assert.Null(details.Counts);
        var legacy = Assert.Single(details.Findings);
        Assert.Null(legacy.AcceptedFinding);
        Assert.Null(legacy.Published);
        Assert.False(legacy.CanDecide);
    }
}

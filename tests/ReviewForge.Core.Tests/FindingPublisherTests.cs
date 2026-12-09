using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FindingPublisherTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly FakeFindingStore _Store = new();
    private readonly FakePullRequestSource _Source = new();
    private readonly ScriptedChatClient _Chat = new();
    private FindingPublisher Publisher => new(_Store, _Source, _Store, new FakeChatClientFactory(_Chat));
    private async Task<(ReviewRun Run, string Id)> Seed()
    {
        var finding = new RichFinding { DedupeKey = "key", RuleId = "bug", Title = "Crash", Severity = "high", Category = "bug", Description = "Missing null guard", Anchor = new("a.cs", 3, 3) };
        var observation = FindingEvidence.Model(finding);
        var now = DateTimeOffset.UtcNow;
        var run = new ReviewRun(Guid.NewGuid(), new("org", "project", "repo", 1), "head-sha", ReviewKind.Full, now.AddMinutes(-1), now, true,
            [new("key", "bug", "high", "Crash", "a.cs", 3, null, FindingJson: JsonSerializer.Serialize(finding, JsonOptions))],
            Pipeline: nameof(RunKind.ReviewDraft), FindingObservations: [observation]);
        await _Store.SaveRunAsync(run, TestContext.Current.CancellationToken);
        var id = observation.Id.ToString("N");
        await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha, FindingDecisionState.Approved, null,
            "header-key", now, 1), 0, TestContext.Current.CancellationToken);
        return (run, id);
    }

    [Theory]
    [InlineData("guard", "busy")]
    [InlineData("version", "approval-conflict")]
    [InlineData("head", "head-changed")]
    [InlineData("run-head", "head-changed")]
    [InlineData("unknown-origin", "approval-conflict")]
    [InlineData("location", "approval-conflict")]
    [InlineData("applied-fix", "approval-conflict")]
    [InlineData("decision", "approval-conflict")]
    [InlineData("missing", "invalid-selection")]
    [InlineData("duplicate", "invalid-selection")]
    public async Task Public_module_rechecks_durable_authority_without_service_gates(string scenario, string error)
    {
        var (run, id) = await Seed();
        if (scenario == "head") _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        if (scenario == "run-head") _Store.Runs[0] = run with { HeadSha = "moved" };
        if (scenario is "unknown-origin" or "location") _Store.Runs[0] = run with { FindingObservations = [run.FindingObservations![0] with
            { Origin = scenario == "unknown-origin" ? CandidateOrigin.Unknown : CandidateOrigin.Model,
              ValidatedLocation = scenario == "location" ? null : run.FindingObservations[0].ValidatedLocation }] };
        if (scenario == "applied-fix")
        {
            var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)! with
                { AppliedFix = new("key", new("a.cs", 3, 3, "new", "reason")) };
            _Store.Runs[0] = run with { Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(finding, JsonOptions) }] };
        }
        if (scenario == "decision") await _Store.TryAppendFindingDecisionAsync(FindingDecision.Record(run.Id, id, run.HeadSha,
            FindingDecisionState.Deferred, null, "header-key", DateTimeOffset.UtcNow, 2), 1, TestContext.Current.CancellationToken);
        PublishFindingSelection selection = new(scenario == "missing" ? "missing" : id, scenario == "version" ? 9 : 1);
        var result = await Publisher.PublishAsync(run.Id, run.HeadSha, scenario == "duplicate" ? [selection, selection] : [selection],
            () => scenario != "guard", true, TestContext.Current.CancellationToken);
        Assert.Equal(error, result.ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
        Assert.All(_Store.Runs[0].Findings, f => Assert.False(f.PublicationAttempted));
    }

    [Theory]
    [InlineData("claim")]
    [InlineData("lease")]
    [InlineData("head")]
    [InlineData("writer")]
    [InlineData("run-head")]
    [InlineData("store")]
    public async Task Final_metadata_awaits_cannot_authorize_a_stale_write(string drift)
    {
        var (run, id) = await Seed();
        var held = true;
        _Store.AfterFindingPublicationAttempted = (_, _, attempted) =>
        {
            if (!attempted) return;
            if (drift is "claim" or "lease") held = false;
            if (drift == "head") _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
            if (drift == "writer") _Source.User = _Source.User with { Id = "other" };
            if (drift == "run-head") _Store.Runs[0] = _Store.Runs[0] with { HeadSha = "moved" };
            if (drift == "store") _Store.BeforeGetRun = _ => throw new IOException("store down");
        };
        var result = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => held, true, TestContext.Current.CancellationToken);
        Assert.False(result.Accepted);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs[0].Findings[0].PublicationAttempted);
        Assert.NotNull(_Store.Runs[0].Findings[0].PublicationIntent);
    }

    [Theory]
    [InlineData("marker")]
    [InlineData("anchor")]
    [InlineData("writer")]
    [InlineData("reply")]
    [InlineData("positive")]
    public async Task Root_recovery_requires_literal_body_anchor_current_writer_and_root_operation(string evidence)
    {
        var (run, id) = await Seed();
        _Source.AfterPost = () => throw new IOException("disconnected");
        var first = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, false, TestContext.Current.CancellationToken);
        Assert.Equal(1, first.UnknownCount);
        var intent = _Store.Runs[0].Findings[0].PublicationIntent!;
        var body = intent.Target.NewBody;
        var comments = new List<ThreadComment>();
        if (evidence == "reply") comments.Add(new(_Source.User.Id, "bot", true, "old root", DateTimeOffset.UtcNow));
        comments.Add(new(evidence == "writer" ? "other" : _Source.User.Id, "bot", true,
            evidence == "marker" ? body[(body.IndexOf("<!-- reviewforge-finding-v1:", StringComparison.Ordinal))..] : body, DateTimeOffset.UtcNow));
        comments.Add(new("human", "Reviewer", false, "later", DateTimeOffset.UtcNow));
        _Source.Threads = [new(99, "key", ReviewThreadStatus.Closed, comments, evidence == "anchor" ? new("wrong.cs", 1, 1) : intent.Target.NewAnchor)];
        _Source.Pr = _Source.Pr with { SourceCommitSha = "new-head" };
        var result = await Publisher.ReconcileAsync(run.Id, [id], () => true, TestContext.Current.CancellationToken);
        Assert.Equal(evidence == "positive" ? 1 : 0, result.AlreadyPostedCount);
        Assert.Equal(evidence == "positive" ? 0 : 1, result.UnknownCount);
        Assert.Single(_Source.PostedFindings);
        Assert.Equal(evidence == "positive", _Store.Runs[0].FindingObservations![0].NewlyPosted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Accepted_output_receipt_uses_independent_cancellation_and_failed_audit_recovers(bool auditFailure)
    {
        var (run, id) = await Seed();
        using var browser = new CancellationTokenSource();
        _Source.RetainPublicationEvidence = true;
        _Source.AfterPost = () =>
        {
            browser.Cancel();
            if (auditFailure) _Store.ThrowOnPublicationReceipt = new IOException("audit down");
        };
        var result = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, browser.Token);
        Assert.Equal(auditFailure ? 1 : 0, result.UnknownCount);
        Assert.Equal(!auditFailure, _Store.Runs[0].Findings[0].Published);
        Assert.Equal(!auditFailure, _Store.Runs[0].FindingObservations![0].NewlyPosted);
        _Store.ThrowOnPublicationReceipt = null;
        Assert.Equal(1, (await Publisher.ReconcileAsync(run.Id, [id], () => true, TestContext.Current.CancellationToken)).AlreadyPostedCount);
        Assert.True(_Store.Runs[0].FindingObservations![0].NewlyPosted);
        Assert.Single(_Source.PostedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Successful_plain_root_or_update_keeps_receipts_and_second_call_is_read_only(bool update)
    {
        var (run, id) = await Seed();
        if (update)
        {
            _Source.Threads = [new(7, "key", ReviewThreadStatus.Active,
                [new(_Source.User.Id, "bot", true, "old finding", DateTimeOffset.UtcNow)], new("old.cs", 1, 1))];
            _Chat.Reset(ScriptedChatClient.Text("""{"key":"key","status":"NoMatch","threadIds":[],"reason":"New impact"}"""));
        }
        else
        {
            var finding = JsonSerializer.Deserialize<RichFinding>(run.Findings[0].FindingJson!, JsonOptions)! with { AnchorDowngraded = true };
            var observation = FindingEvidence.Model(finding) with { Id = run.FindingObservations![0].Id };
            _Store.Runs[0] = run with { FindingObservations = [observation], Findings = [run.Findings[0] with { FindingJson = JsonSerializer.Serialize(finding, JsonOptions) }] };
        }
        var first = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, TestContext.Current.CancellationToken);
        Assert.True(first.Accepted, first.ErrorCode);
        Assert.Equal(1, first.PostedCount);
        Assert.Equal(0, first.FailedCount);
        Assert.Equal(0, first.NotAttemptedCount);
        var retry = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, false, TestContext.Current.CancellationToken);
        Assert.Equal(1, retry.AlreadyPostedCount);
        Assert.Equal(update ? 1 : 0, _Source.Replies.Count);
        Assert.Equal(update ? 0 : 1, _Source.GeneralComments.Count);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("drift")]
    [InlineData("failure")]
    public async Task Comparison_preserves_verdict_and_requires_current_discussion_before_suppressing(string scenario)
    {
        var (run, id) = await Seed();
        _Source.Threads = [new(7, null, ReviewThreadStatus.Active,
            [new("human", "Reviewer", false, "same defect", DateTimeOffset.UtcNow)])];
        _Chat.Reset(ScriptedChatClient.Text("""{"key":"key","status":"Duplicate","threadIds":[7],"reason":"Same defect"}"""));
        if (scenario == "failure") _Store.ThrowOnComparisonSave = new IOException("metadata unavailable");
        if (scenario == "drift") _Store.AfterFindingComparisonsSave = () => _Source.Threads[0] = _Source.Threads[0] with { Status = ReviewThreadStatus.Closed };
        var result = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, TestContext.Current.CancellationToken);
        Assert.Equal(scenario == "duplicate", result.Accepted);
        if (scenario == "duplicate") Assert.Equal(FindingComparisonStatus.Duplicate, result.Findings[0].Comparison!.Status);
        else Assert.Equal("comparison-unavailable", result.ErrorCode);
        Assert.Empty(_Source.PostedFindings);
        Assert.Empty(_Source.Replies);
    }

    [Fact]
    public async Task Failed_cleanup_preserves_unknown_and_original_attempt_cannot_be_replayed()
    {
        var (run, id) = await Seed();
        _Source.BeforeGetPullRequest = () =>
        {
            if (!_Store.Runs[0].Findings[0].PublicationAttempted) return;
            _Store.ThrowOnPublicationIntent = new IOException("cleanup failed");
            throw new IOException("head unavailable");
        };
        var failed = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, TestContext.Current.CancellationToken);
        Assert.Equal(1, failed.UnknownCount);
        _Store.ThrowOnPublicationIntent = null;
        _Source.BeforeGetPullRequest = null;
        var unknown = await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, TestContext.Current.CancellationToken);
        Assert.Equal(1, unknown.UnknownCount);
        var intent = _Store.Runs[0].Findings[0].PublicationIntent!;
        _Source.Threads = [new(70, "key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, intent.Target.NewBody, DateTimeOffset.UtcNow)], intent.Target.NewAnchor)];
        _Source.Pr = _Source.Pr with { SourceCommitSha = "moved" };
        Assert.Equal(1, (await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 99)], () => true, true, TestContext.Current.CancellationToken)).AlreadyPostedCount);
        Assert.Empty(_Source.PostedFindings);
    }

    [Fact]
    public async Task Historical_attempts_reconcile_through_isolated_reader_and_never_create_new_intents()
    {
        var (run, id) = await Seed();
        _Store.Runs[0] = run with { Findings = [run.Findings[0] with { PublicationAttempted = true }] };
        _Source.Threads = [new(7, "key", ReviewThreadStatus.Closed, [new("old-bot", "bot", true, "legacy root", DateTimeOffset.UtcNow)])];
        var result = await Publisher.ReconcileAsync(run.Id, [id], () => true, TestContext.Current.CancellationToken);
        Assert.Equal(1, result.AlreadyPostedCount);
        Assert.Null(_Store.Runs[0].Findings[0].PublicationIntent);
        Assert.Empty(_Source.PostedFindings);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("root")]
    [InlineData("anchor")]
    [InlineData("owner")]
    [InlineData("writer")]
    [InlineData("body")]
    [InlineData("positive")]
    public async Task Update_recovery_is_bound_to_original_target_root_and_exact_append(string evidence)
    {
        var (run, id) = await Seed();
        var original = new ReviewThread(7, "key", ReviewThreadStatus.Active,
            [new(_Source.User.Id, "bot", true, "old finding", DateTimeOffset.UtcNow)], new("old.cs", 1, 1));
        _Source.Threads = [original];
        _Chat.Reset(ScriptedChatClient.Text("""{"key":"key","status":"NoMatch","threadIds":[],"reason":"New impact"}"""));
        _Source.AfterReply = (_, _) => throw new IOException("disconnected");
        Assert.Equal(1, (await Publisher.PublishAsync(run.Id, run.HeadSha, [new(id, 1)], () => true, true, TestContext.Current.CancellationToken)).UnknownCount);
        var intent = _Store.Runs[0].Findings[0].PublicationIntent!;
        var root = original.Comments[0] with { AuthorId = evidence == "owner" ? "other" : _Source.User.Id,
            Text = evidence == "root" ? intent.Target.NewBody : original.Comments[0].Text };
        _Source.Threads = [original with { Id = evidence == "id" ? 99 : 7, Status = ReviewThreadStatus.Closed,
            Anchor = evidence == "anchor" ? new("a.cs", 3, 3) : original.Anchor,
            Comments = [root, new(evidence == "writer" ? "other" : _Source.User.Id, "bot", true,
                evidence == "body" ? intent.Target.NewBody : intent.Target.UpdateBody, DateTimeOffset.UtcNow),
                new("human", "Reviewer", false, "later", DateTimeOffset.UtcNow)] }];
        Assert.Equal(evidence == "positive" ? 1 : 0,
            (await Publisher.ReconcileAsync(run.Id, [id], () => true, TestContext.Current.CancellationToken)).AlreadyPostedCount);
        Assert.Single(_Source.Replies);
        Assert.Empty(_Source.PostedFindings);
        Assert.False(_Store.Runs[0].FindingObservations![0].NewlyPosted);
    }

    [Theory]
    [InlineData("format")]
    [InlineData("head")]
    [InlineData("writer")]
    [InlineData("id")]
    [InlineData("key")]
    [InlineData("body")]
    [InlineData("update-body")]
    [InlineData("anchor")]
    [InlineData("root")]
    [InlineData("target")]
    public void Malformed_frozen_data_fails_visibly(string corrupt)
    {
        var target = new FixSourceTargetIntent(new("a.cs", 1, 1), "body", null, null, null, "update");
        var intent = new FindingPublicationIntent(1, "head", "bot", "id", "key", target, null, null, true);
        intent = corrupt switch
        {
            "format" => intent with { Format = 2 }, "head" => intent with { HeadSha = "" },
            "writer" => intent with { WriterId = "" }, "id" => intent with { FindingId = "" },
            "key" => intent with { DedupeKey = "" }, "body" => intent with { Target = target with { NewBody = "" } },
            "update-body" => intent with { Target = target with { UpdateBody = "" } },
            "anchor" => intent with { Target = target with { NewAnchor = new("a.cs", 2, 1) } },
            "root" => intent with { ExistingStatus = ReviewThreadStatus.Active },
            _ => intent with { Target = target with { ExistingThreadId = 7 } },
        };
        Assert.Throws<InvalidOperationException>(intent.Validate);
    }

    [Fact]
    public async Task Reconciliation_returns_safe_errors_and_never_uses_new_format_legacy_key_fallback()
    {
        var (run, id) = await Seed();
        var noAttempt = await Publisher.ReconcileAsync(run.Id, [id], () => true, TestContext.Current.CancellationToken);
        Assert.Equal(1, noAttempt.UnknownCount);
        Assert.Equal("busy", (await Publisher.ReconcileAsync(run.Id, [id], () => false, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("reconciliation-unavailable", (await Publisher.ReconcileAsync(Guid.NewGuid(), [id], () => true, TestContext.Current.CancellationToken)).ErrorCode);
        Assert.Equal("reconciliation-unavailable", (await Publisher.ReconcileAsync(run.Id, ["missing"], () => true, TestContext.Current.CancellationToken)).ErrorCode);
    }
}

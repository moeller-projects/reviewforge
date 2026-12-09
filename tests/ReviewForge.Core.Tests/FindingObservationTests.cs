using System.Text.Json;
using System.Text.Json.Nodes;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests;

public sealed class FindingObservationTests : IDisposable
{
    [Fact]
    public void Likelihood_defaults_and_legacy_json_are_backward_compatible()
    {
        Assert.Equal(new[] { 0, 1, 2, 3 }, Enum.GetValues<FindingLikelihood>().Select(v => (int)v));
        var finding = Finding("k");
        Assert.Equal(FindingLikelihood.Unknown, finding.Likelihood);
        Assert.Null(finding.Trigger);
        var json = JsonSerializer.SerializeToNode(FindingObservation.Create(finding))!.AsObject();
        json.Remove("Likelihood");
        json.Remove("Trigger");
        var legacy = json.Deserialize<FindingObservation>()!;
        Assert.Equal(FindingLikelihood.Unknown, legacy.Likelihood);
        Assert.Null(legacy.Trigger);
    }

    [Fact]
    public void Observation_records_bounded_trigger_and_resets_optional_grade()
    {
        var finding = Finding("k");
        using var ctx = Context(finding);
        ctx.ObserveVerification(finding, FindingVerificationStatus.Confirmed, "ok", "test",
            likelihood: FindingLikelihood.Plausible, trigger: new string('x', 1100));
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingLikelihood.Plausible, observation.Likelihood);
        Assert.Equal(new string('x', 1000), observation.Trigger);
        ctx.ObserveVerification(finding, FindingVerificationStatus.Failed, "failed", "test");
        observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingLikelihood.Unknown, observation.Likelihood);
        Assert.Null(observation.Trigger);
    }

    private readonly string _RepoDir = Path.Combine(Path.GetTempPath(), "reviewforge-observation-" + Guid.NewGuid().ToString("N"));

    public FindingObservationTests()
    {
        Directory.CreateDirectory(_RepoDir);
        File.WriteAllText(Path.Combine(_RepoDir, "code.cs"), "var value = ReadValue();");
    }

    public void Dispose() => Directory.Delete(_RepoDir, recursive: true);

    private ReviewContext VerifierContext(params RichFinding[] findings)
    {
        var ctx = Context(findings.Select(f => f with { Anchor = new("code.cs", 1, 1) }).ToArray());
        ctx.Repository = ctx.Repository with { RepoDir = _RepoDir };
        return ctx;
    }

    private static RichFinding Finding(string key, string rule = "security/test") => new()
    {
        DedupeKey = key, RuleId = rule, Severity = "high", Category = "security",
        Title = "Candidate", Description = "Full claim", Snippet = "original snippet",
    };

    private static ReviewContext Context(params RichFinding[] findings) => new(new("org", "project", "repo", 1), DateTimeOffset.UtcNow)
    {
        Repository = new() { RepoDir = Path.GetTempPath() },
        Reasoning = new() { Result = new ReviewResult { Findings = findings, Narrative = new(), Uncertainties = [] } },
        Validation = new() { AcceptedFindings = findings },
    };

    [Fact]
    public async Task Model_tool_homoglyph_rule_cannot_bypass_disabled_verification()
    {
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), new RuleBookComposer().Compose(["code.cs"], []));
        tools.GetRulebook("security");
        var registry = new ReviewForge.Core.AutoFix.FindingFixerRegistry([new ReviewForge.Core.AutoFix.Fixers.HomoglyphIdentifierFixer("homoglyph/mixed-script-identifier")]);
        Assert.True(registry.TryGet("homoglyph/mixed-script-identifier", out _));
        Assert.StartsWith("recorded finding", tools.RecordFinding("homoglyph/mixed-script-identifier", "Candidate", "high", "security",
            "Analyzer-looking claim", "var value = ReadValue();", filePath: "code.cs", startLine: 1));
        var finding = Assert.Single(collector.Findings);
        using var ctx = Context(finding);
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient())),
            new() { Enabled = false }).ExecuteAsync(ctx, CancellationToken.None);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("disabled", observation.VerificationReason);
    }

    [Fact]
    public async Task Model_homoglyph_is_genuinely_verified_and_origin_survives_reanchoring_snapshot()
    {
        var collector = new ReviewCollector();
        var tools = new ReviewTools(collector, new ContextStore(), new RuleBookComposer().Compose(["code.cs"], []));
        tools.GetRulebook("security");
        tools.RecordFinding("homoglyph/mixed-script-identifier", "Candidate", "high", "security", "Claim",
            "var value = ReadValue();", filePath: "code.cs", startLine: 1);
        var finding = Assert.Single(collector.Findings);
        using var ctx = Context(finding);
        ctx.Repository = ctx.Repository with { RepoDir = _RepoDir };
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        var chat = new ScriptedChatClient(ScriptedChatClient.Text($"[{{\"key\":\"{finding.DedupeKey}\",\"verdict\":\"confirmed\",\"reason\":\"evidence\"}}]"));
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true }).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(1, chat.Calls);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(CandidateOrigin.Model, observation.Origin);
        Assert.Equal(FindingVerificationStatus.Confirmed, observation.Verification);
        Assert.Null(observation.AnalyzerId);
        var reanchored = finding with { Anchor = new("code.cs", 2, 2) };
        ctx.ObserveValidation(reanchored, FindingValidationStatus.Accepted, "reanchored");
        ctx.ObserveVerification(reanchored, FindingVerificationStatus.Deterministic, "forged", "homoglyph-analyzer");
        var snapshot = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(observation.Id, snapshot.Id);
        Assert.Equal(new FindingValidatedLocation(new("code.cs", 2, 2), false), snapshot.ValidatedLocation);
        Assert.Equal(CandidateOrigin.Model, snapshot.Origin);
        Assert.Null(snapshot.AnalyzerId);
        Assert.Equal(CandidateOrigin.Model, JsonSerializer.Deserialize<FindingObservation>(JsonSerializer.Serialize(snapshot))!.Origin);
    }

    [Fact]
    public async Task Actual_server_analyzer_stamps_recognized_origin_at_ingestion()
    {
        using var ctx = Context();
        ctx.Repository = ctx.Repository with
        {
            RepoDir = _RepoDir, ReviewableFiles = new HashSet<string>(),
            DiffText = "diff --git a/code.cs b/code.cs\n--- a/code.cs\n+++ b/code.cs\n@@ -0,0 +1,1 @@\n+var fileNаme = value;\n",
        };
        var chat = new ScriptedChatClient();
        await new ExecuteReasoningStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), 10000, 1000).ExecuteAsync(ctx, CancellationToken.None);
        File.WriteAllText(Path.Combine(_RepoDir, "code.cs"), "var fileNаme = value;");
        ctx.Fetch = ctx.Fetch with { ChangedFileManifest = [new("code.cs", ChangedFileType.Edit)] };
        await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        var accepted = Assert.Single(ctx.Validation.AcceptedFindings);
        var run = new ReviewRun(Guid.NewGuid(), ctx.Pr, "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new(accepted.DedupeKey!, accepted.RuleId, accepted.Severity, accepted.Title, "code.cs", 1, null,
                FindingJson: JsonSerializer.Serialize(accepted, new JsonSerializerOptions(JsonSerializerDefaults.Web)))], FindingObservations: [observation]);
        Assert.True(FindingEligibility.CanApprove(run, observation.Id.ToString("N"), DecisionOrigin.Policy));
        Assert.NotNull(observation.ValidatedLocation);
        Assert.Equal(CandidateOrigin.Analyzer, observation.Origin);
        Assert.Equal(FindingObservation.HomoglyphAnalyzerId, observation.AnalyzerId);
        Assert.True(observation.IsRecognizedAnalyzer);
        Assert.Equal(FindingVerificationStatus.Deterministic, observation.Verification);
        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public void Same_key_observations_do_not_borrow_origin_or_verifier_updates()
    {
        var collector = new ReviewCollector(["key"]);
        var model = Finding("key", "homoglyph/test");
        var analyzer = Finding("key", "homoglyph/test");
        collector.RecordSuppressedFinding(model);
        collector.RecordSuppressedAnalyzerFinding(analyzer);
        collector.AddFinding(model);
        collector.MarkRegressed("key");
        using var ctx = Context(model);
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        model.Anchor = new("code.cs", 1, 1);
        ctx.ObserveValidation(model, FindingValidationStatus.Accepted, "anchor-in-diff");
        ctx.ObserveVerification(model, FindingVerificationStatus.Confirmed, "evidence", "read-only-verifier/fast");
        var observations = ctx.SnapshotFindingObservations();
        Assert.Equal(3, observations.Count);
        Assert.Equal(CandidateOrigin.Model, observations[0].Origin);
        Assert.Equal(CandidateOrigin.Analyzer, observations[1].Origin);
        Assert.Equal(FindingVerificationStatus.Deterministic, observations[1].Verification);
        Assert.Null(observations[0].ValidatedLocation);
        Assert.Null(observations[1].ValidatedLocation);
        Assert.Equal(new FindingValidatedLocation(model.Anchor!, false), observations[2].ValidatedLocation);
        Assert.Equal(CandidateOrigin.Model, observations[2].Origin);
        Assert.Equal(FindingVerificationStatus.Confirmed, observations[2].Verification);
        Assert.NotEqual(observations[0].Id, observations[2].Id);
        Assert.Equal(CandidateOrigin.Unknown, FindingObservation.Create(Finding("old", "homoglyph/test")).Origin);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Actual_validation_binds_post_reanchor_location_without_rewriting_candidate(bool weak, bool verify)
    {
        File.WriteAllText(Path.Combine(_RepoDir, "code.cs"), "// header\nvar meaningfulValue = ReadImportantValue();\n}");
        var finding = Finding("candidate") with
        {
            Snippet = weak ? "}" : "var meaningfulValue = ReadImportantValue();",
            Anchor = new("code.cs", weak ? 3 : 1, weak ? 3 : 1), Suggestion = "correction",
        };
        var collector = new ReviewCollector();
        collector.AddFinding(finding);
        var original = Assert.Single(collector.FindingObservations);
        using var ctx = Context(finding);
        ctx.Repository = ctx.Repository with { RepoDir = _RepoDir };
        ctx.Fetch = ctx.Fetch with { ChangedFileManifest = [new("code.cs", ChangedFileType.Edit)] };
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("""[{"key":"candidate","verdict":"confirmed","reason":"evidence"}]"""));
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = verify })
            .ExecuteAsync(ctx, CancellationToken.None);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(original.Id, observation.Id);
        Assert.Equal(original.FindingJson, observation.FindingJson);
        var accepted = Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(weak ? 3 : 2, accepted.Anchor!.StartLine);
        Assert.Equal(weak, accepted.AnchorDowngraded);
        Assert.Equal(new FindingValidatedLocation(accepted.Anchor, weak), observation.ValidatedLocation);
        var roundtrip = JsonSerializer.Deserialize<FindingObservation>(JsonSerializer.Serialize(observation))!;
        Assert.Equal(observation, roundtrip);
        var run = new ReviewRun(Guid.NewGuid(), ctx.Pr, "head", ReviewKind.Full, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, true,
            [new("candidate", finding.RuleId, finding.Severity, finding.Title, "code.cs", accepted.Anchor.StartLine, null,
                FindingJson: JsonSerializer.Serialize(accepted with { Suggestion = null }, new JsonSerializerOptions(JsonSerializerDefaults.Web)))],
            FindingObservations: [roundtrip]);
        var source = new FakePullRequestSource();
        var envelope = new FixSourceReview(run, source.Pr, source.User, new(), [], [accepted], "summary");
        var restoredEnvelope = JsonSerializer.Deserialize<FixSourceReview>(JsonSerializer.Serialize(envelope))!;
        Assert.Equal(observation.ValidatedLocation, Assert.Single(restoredEnvelope.Run.FindingObservations!).ValidatedLocation);
        var id = observation.Id.ToString("N");
        var decision = FindingDecision.Record(run.Id, id, "head", FindingDecisionState.Approved, null, "header-key", DateTimeOffset.UtcNow, 1);
        Assert.True(FindingEligibility.CanPublish(restoredEnvelope.Run, id, decision));
        Assert.True(FindingEligibility.CanPublish(run, id, decision));
        Assert.Equal(verify, FindingEligibility.CanApprove(run, id, DecisionOrigin.Policy));
        // A later rejection must revoke the earlier location witness on this observation.
        finding.Anchor = null;
        await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
        var rejected = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Null(rejected.ValidatedLocation);
        Assert.False(FindingEligibility.CanPublish(run with { FindingObservations = [rejected] }, id, decision));
    }

    [Fact]
    public async Task Validation_retains_rejected_full_candidates_and_reasons()
    {
        using var ctx = Context(Finding("rejected"));
        await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
        Assert.Empty(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations()!);
        Assert.Equal(FindingValidationStatus.Rejected, observation.Validation);
        Assert.Equal("no-anchor", observation.ValidationReason);
        Assert.Equal("Full claim", JsonSerializer.Deserialize<RichFinding>(observation.FindingJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Description);
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal(1, FindingObservationCounts.From([observation]).Rejected);
    }

    [Theory]
    [InlineData(false, false, "anchor-unverified")]
    [InlineData(true, false, "not-in-diff")]
    [InlineData(true, true, "anchor-in-diff")]
    public async Task Anchor_validation_outcomes_are_explainable(bool exists, bool changed, string reason)
    {
        var dir = Path.Combine(Path.GetTempPath(), "reviewforge-observation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const string snippet = "var meaningfulValue = ReadImportantValue();";
            if (exists) File.WriteAllText(Path.Combine(dir, "file.cs"), snippet);
            var finding = Finding("candidate") with { Snippet = snippet, Anchor = new("file.cs", 1, 1) };
            using var ctx = Context(finding);
            ctx.Repository = ctx.Repository with { RepoDir = dir };
            ctx.Fetch = ctx.Fetch with { ChangedFileManifest = changed ? [new("file.cs", ChangedFileType.Edit)] : [] };
            await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
            var observation = Assert.Single(ctx.SnapshotFindingObservations());
            Assert.Equal(reason, observation.ValidationReason);
            Assert.Equal(changed ? FindingValidationStatus.Accepted : FindingValidationStatus.Rejected, observation.Validation);
            Assert.Equal("anchor-diff-validation", observation.ValidationProvenance);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("confirmed", FindingVerificationStatus.Confirmed)]
    [InlineData("rejected", FindingVerificationStatus.Rejected)]
    public async Task Lightweight_verdict_retains_reason_and_provenance(string verdict, FindingVerificationStatus expected)
    {
        using var ctx = VerifierContext(Finding("candidate"));
        var chat = new ScriptedChatClient(ScriptedChatClient.Text($"[{{\"key\":\"candidate\",\"verdict\":\"{verdict}\",\"reason\":\"evidence\"}}]"));
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true }).ExecuteAsync(ctx, CancellationToken.None);
        var observation = Assert.Single(ctx.SnapshotFindingObservations()!);
        Assert.Equal(expected, observation.Verification);
        Assert.Equal("evidence", observation.VerificationReason);
        Assert.Equal("read-only-verifier/fast", observation.VerificationProvenance);
    }

    [Fact]
    public void Verification_explanation_is_bounded_serializable_and_cleared_on_a_new_observation()
    {
        var finding = Finding("candidate");
        using var ctx = Context(finding);
        ctx.ObserveVerification(finding, FindingVerificationStatus.Unverified, "insufficient-context", "lightweight-verifier/fast",
            new string('x', 1001));
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(1000, observation.VerificationExplanation!.Length);
        var json = JsonSerializer.Serialize(observation);
        Assert.Equal(observation, JsonSerializer.Deserialize<FindingObservation>(json));
        var legacy = JsonNode.Parse(json)!.AsObject();
        legacy.Remove("VerificationExplanation");
        Assert.Null(JsonSerializer.Deserialize<FindingObservation>(legacy.ToJsonString())!.VerificationExplanation);

        ctx.ObserveVerification(finding, FindingVerificationStatus.Confirmed, "evidence", "lightweight-verifier/fast");
        Assert.Null(Assert.Single(ctx.SnapshotFindingObservations()).VerificationExplanation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_verdict_is_not_confirmation_and_is_retained_on_strict_failure(bool strict)
    {
        using var ctx = VerifierContext(Finding("candidate"));
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(ScriptedChatClient.Text("[]")))), new() { Enabled = true });
        if (strict) await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        else await stage.ExecuteAsync(ctx, CancellationToken.None);
        var observation = Assert.Single(ctx.SnapshotFindingObservations()!);
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("missing-verdict", observation.VerificationReason);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Theory]
    [InlineData(false, """[{"key":"candidate"}]""")]
    [InlineData(true, """[{"key":"candidate"}]""")]
    [InlineData(false, """[{"key":"candidate","verdict":"unknown"}]""")]
    [InlineData(true, """[{"key":"candidate","verdict":"unknown"}]""")]
    public async Task Invalid_verdict_is_unverified_and_fails_strict_drafts(bool strict, string response)
    {
        using var ctx = VerifierContext(Finding("candidate"));
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var stage = new VerifyFindingsStage(
            new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(ScriptedChatClient.Text(response)))), new() { Enabled = true });

        if (strict) await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        else await stage.ExecuteAsync(ctx, CancellationToken.None);

        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("missing-verdict", observation.VerificationReason);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Malformed_verification_records_failure_before_strict_throw_or_fail_open(bool strict)
    {
        using var ctx = VerifierContext(Finding("candidate"));
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("bad"), ScriptedChatClient.Text("bad"));
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true });
        if (strict) await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        else await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(FindingVerificationStatus.Failed, Assert.Single(ctx.SnapshotFindingObservations()!).Verification);
    }

    [Fact]
    public void Deterministic_origin_survives_failure_before_verification_stage()
    {
        var collector = new ReviewCollector();
        collector.AddAnalyzerFinding(Finding("deterministic", "homoglyph/test"));
        var observation = Assert.Single(collector.FindingObservations);
        Assert.Equal(FindingVerificationStatus.Deterministic, observation.Verification);
        Assert.Equal("homoglyph-analyzer", observation.VerificationProvenance);
    }

    [Fact]
    public async Task Disabled_verification_does_not_hide_deterministic_provenance()
    {
        var collector = new ReviewCollector();
        collector.AddFinding(Finding("model"));
        collector.AddAnalyzerFinding(Finding("deterministic", "homoglyph/test"));
        using var ctx = Context(collector.Findings.ToArray());
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient())), new() { Enabled = false }).ExecuteAsync(ctx, CancellationToken.None);
        var observations = ctx.SnapshotFindingObservations()!;
        Assert.Equal("disabled", observations[0].VerificationReason);
        Assert.Equal(FindingVerificationStatus.Unverified, observations[0].Verification);
        Assert.Equal(FindingVerificationStatus.Deterministic, observations[1].Verification);
    }

    [Fact]
    public async Task Cap_and_trivial_skips_are_explicit_and_strict_cap_leaves_observations()
    {
        using var ctx = VerifierContext(Finding("first"), Finding("second"));
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient(ScriptedChatClient.Text("[]")))), new() { Enabled = true, MaxFindings = 1 });
        await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal("finding-cap", ctx.SnapshotFindingObservations()![1].VerificationReason);
        ctx.RunKind = RunKind.ReviewDraft;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        Assert.All(ctx.SnapshotFindingObservations()!, o => Assert.Equal("finding-cap", o.VerificationReason));
        ctx.Reasoning = ctx.Reasoning with { Result = ctx.RequireResult() with { ReviewDepth = "trivial diff — no agent run" } };
        await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.All(ctx.SnapshotFindingObservations()!, o => Assert.Equal("trivial-diff", o.VerificationReason));
    }

    [Fact]
    public async Task Prompt_budget_omissions_are_unverified_and_strict_failure_keeps_the_snapshot()
    {
        using var ctx = VerifierContext(Finding("candidate"));
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(new ScriptedChatClient())), new() { Enabled = true, MaxPromptChars = 80 });
        await stage.ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal("prompt-budget", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
        ctx.RunKind = RunKind.ReviewDraft;
        await Assert.ThrowsAsync<InvalidOperationException>(() => stage.ExecuteAsync(ctx, CancellationToken.None));
        Assert.Equal("prompt-budget", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
    }

    [Fact]
    public async Task Verifier_cannot_reject_deterministic_or_cap_omitted_findings()
    {
        var collector = new ReviewCollector();
        collector.AddFinding(Finding("first") with { Anchor = new("code.cs", 1, 1) });
        collector.AddFinding(Finding("second") with { Anchor = new("code.cs", 1, 1) });
        collector.AddAnalyzerFinding(Finding("deterministic", "homoglyph/test") with { Anchor = new("code.cs", 1, 1) });
        using var ctx = Context(collector.Findings.ToArray());
        ctx.Repository = ctx.Repository with { RepoDir = _RepoDir };
        ctx.Reasoning = ctx.Reasoning with { Collector = collector };
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("""[{"key":"first","verdict":"confirmed"},{"key":"second","verdict":"rejected"},{"key":"deterministic","verdict":"rejected"}]"""));
        await new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true, MaxFindings = 1 }).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Equal(3, ctx.Validation.AcceptedFindings.Count);
        Assert.Equal("finding-cap", ctx.SnapshotFindingObservations()[1].VerificationReason);
        Assert.Equal(FindingVerificationStatus.Deterministic, ctx.SnapshotFindingObservations()[2].Verification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Finalization_persists_rejected_observations_without_identity_rows(bool draft)
    {
        using var ctx = Context(Finding("rejected"));
        ctx.Fetch = ctx.Fetch with { PullRequest = new FakePullRequestSource().Pr };
        ctx.RunKind = draft ? RunKind.ReviewDraft : RunKind.Review;
        await new ValidateFindingsStage().ExecuteAsync(ctx, CancellationToken.None);
        var store = new FakeFindingStore();
        await new BeginRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        Assert.Null(Assert.Single(store.Runs).FindingObservations);
        await new PersistRunStage(store).ExecuteAsync(ctx, CancellationToken.None);
        if (!draft)
        {
            Assert.False(Assert.Single(store.Runs).Success);
            await new CompleteReviewSourceStage(store).ExecuteAsync(ctx, CancellationToken.None);
        }
        var run = Assert.Single(store.Runs);
        Assert.True(run.Success);
        Assert.Empty(run.Findings);
        Assert.Equal("no-anchor", Assert.Single(run.FindingObservations!).ValidationReason);
        Assert.Empty(await store.GetKnownDedupeKeysAsync(ctx.Pr, CancellationToken.None));
    }

    [Fact]
    public void Counts_do_not_mistake_carried_or_reconciled_publications_for_new_posts()
    {
        var candidate = FindingObservation.Create(Finding("candidate")) with { Validation = FindingValidationStatus.Accepted };
        var known = FindingObservation.Create(Finding("known"), previouslyKnown: true);
        var counts = FindingObservationCounts.From([candidate, known]);
        Assert.Equal(2, counts.Candidates);
        Assert.Equal(1, counts.Accepted);
        Assert.Equal(1, counts.PreviouslyKnown);
        Assert.Equal(0, counts.NewlyPosted);
        Assert.Equal(1, FindingObservationCounts.From([candidate with { NewlyPosted = true }, known]).NewlyPosted);
    }

    [Fact]
    public void Collector_snapshot_survives_incomplete_reasoning_and_preserves_original_payload()
    {
        var collector = new ReviewCollector(["known"]);
        var finding = Finding("new");
        collector.AddFinding(finding);
        collector.RecordSuppressedFinding(Finding("known"));
        finding.Anchor = new("changed-later.cs", 1, 1);
        using var ctx = Context();
        ctx.Reasoning = ctx.Reasoning with { Collector = collector, Result = null };
        var observations = ctx.SnapshotFindingObservations()!;
        Assert.Contains("Full claim", observations[0].FindingJson);
        Assert.DoesNotContain("changed-later.cs", observations[0].FindingJson);
        var counts = FindingObservationCounts.From(observations);
        Assert.Equal(2, counts.Candidates);
        Assert.Equal(1, counts.PreviouslyKnown);
        Assert.Equal(0, counts.Accepted);
    }
}

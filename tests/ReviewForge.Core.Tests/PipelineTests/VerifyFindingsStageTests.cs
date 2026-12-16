using System.Text.Json;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Pipeline.Stages;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Core.Tests.PipelineTests;

public sealed class VerifyFindingsStageTests : IDisposable
{
    [Fact]
    public async Task Verification_uses_the_same_rulebook_snapshot_even_after_an_operator_override_changes()
    {
        var rulesDir = _RepoDir + "-rules";
        Directory.CreateDirectory(rulesDir);
        var overridePath = Path.Combine(rulesDir, "general.json");
        void WriteRule(string description) => File.WriteAllText(overridePath, JsonSerializer.Serialize(new RulePack(
            "general", "General", 1, new(true, [], [], []),
            [new Rule("general.other", "Other", description, "security", "high", true)])));
        const string original = "Captured operator exclusions: verify existing parameterization.";
        const string replacement = "Changed operator exclusions that must not replace the captured snapshot.";
        try
        {
            WriteRule(original);
            var chat = new ScriptedChatClient(
                ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?> { ["pack"] = "general" })),
                ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?>
                {
                    ["ruleId"] = "general.other", ["title"] = "Raw query", ["severity"] = "high", ["category"] = "security",
                    ["description"] = "The changed query accepts untrusted input.", ["snippet"] = "var query = raw;",
                    ["filePath"] = "src/A.cs", ["startLine"] = 2,
                })),
                ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Checked the query." })));
            var agent = new NativeReviewAgent(new FakeChatClientFactory(chat), new AgentOptions { RuleSetsPath = rulesDir });
            var source = new FakePullRequestSource();
            using var ctx = Ctx();
            ctx.Fetch = ctx.Fetch with { PullRequest = source.Pr, ChangedFileManifest = [new("src/A.cs", ChangedFileType.Edit)] };
            ctx.Repository = ctx.Repository with { DiffText = "diff --git a/src/A.cs b/src/A.cs\n--- a/src/A.cs\n+++ b/src/A.cs\n@@ -2 +2 @@\n-return 0;\n+var query = raw;\n" };
            ctx.Repository = ctx.Repository with { Diff = ReviewForge.Core.Analysis.DiffIndex.Parse(ctx.Repository.DiffText) };
            await new ExecuteReasoningStage(agent, trivialDiffSkipEnabled: false).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            var captured = Assert.IsType<RuleBook>(ctx.Reasoning.RuleBook);
            Assert.Equal(original, captured.Rules["general.other"].Description);
            ctx.Validation = ctx.Validation with { AcceptedFindings = ctx.RequireResult().Findings };
            WriteRule(replacement);
            Assert.NotEqual(captured.VersionHash, agent.ComposeRuleBook(["src/A.cs"], []).VersionHash);
            var key = Assert.Single(ctx.Validation.AcceptedFindings).DedupeKey!;
            chat.Reset(ScriptedChatClient.Text(JsonSerializer.Serialize(new[] { new { key, verdict = "confirmed", reason = "src/A.cs:2", likelihood = "plausible" } })));

            await new VerifyFindingsStage(agent, new() { Enabled = true }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

            var prompt = chat.Received.Last().Last().Text!;
            Assert.Contains(original, prompt);
            Assert.DoesNotContain(replacement, prompt);
            Assert.Same(captured, ctx.Reasoning.RuleBook);
            Assert.Equal(captured.VersionHash, ctx.DiagnosticRuleBookVersion);
            Assert.Equal(FindingVerificationStatus.Confirmed, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
        }
        finally { Directory.Delete(rulesDir, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_missing_captured_rule_is_visible_and_never_sent_to_the_model(bool draft)
    {
        using var ctx = draft ? DraftCtx(Finding("k1")) : Ctx(Finding("k1"));
        ctx.Reasoning = ctx.Reasoning with { RuleBook = new RuleBook([]) };
        var chat = new ScriptedChatClient();
        var error = await Record.ExceptionAsync(() => Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken));

        if (draft) Assert.IsType<InvalidOperationException>(error);
        else Assert.Null(error);
        Assert.Equal(0, chat.Calls);
        Assert.Equal("rule-unavailable", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
        Assert.Equal(FindingVerificationStatus.Unverified, ctx.SnapshotFindingObservations()[0].Verification);
    }

    [Fact]
    public async Task Likelihood_counter_records_retained_verdict_grades_with_rule_and_likelihood_tags()
    {
        var rule = "test/likelihood-" + Guid.NewGuid().ToString("N");
        var measurements = new ConcurrentBag<(long Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name == "reviewforge.findings.likelihood") l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            var copied = tags.ToArray();
            if (copied.Any(t => t.Key == "rule" && Equals(t.Value, rule))) measurements.Add((value, copied));
        });
        listener.Start();
        using var ctx = Ctx(Finding("expected", rule: rule), Finding("plausible", rule: rule),
            Finding("theoretical", rule: rule), Finding("unknown", rule: rule), Finding("rejected", rule: rule),
            Finding("abstained", rule: rule), Finding("unclear", rule: rule), Finding("missing", rule: rule));
        var response = JsonSerializer.Serialize(new[] { "expected", "plausible", "theoretical", "unknown", "rejected", "abstained", "unclear" }
            .Select(key => new { key, verdict = key == "rejected" ? "rejected" : key is "abstained" or "unclear" ? "insufficient-context" : "confirmed",
                likelihood = key == "abstained" ? "theoretical" : key == "rejected" ? "expected" : key, trigger = "Caller.cs:1 empty input" }));
        await Stage(new ScriptedChatClient(ScriptedChatClient.Text(response)), new()
        {
            Enabled = true,
        }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "expected", "plausible", "theoretical", "theoretical", "unknown", "unknown" },
            measurements.Select(m => m.Tags.Single(t => t.Key == "likelihood").Value!.ToString()).Order().ToArray());
        Assert.All(measurements, m => { Assert.Equal(1, m.Value); Assert.Equal(2, m.Tags.Length); });
        Assert.All(ctx.SnapshotFindingObservations().Where(o => o.DedupeKey is "rejected" or "unclear" or "missing"),
            o => { Assert.Equal(FindingLikelihood.Unknown, o.Likelihood); Assert.Null(o.Trigger); });
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("trivial")]
    [InlineData("failed")]
    public async Task Grading_leaves_disabled_trivial_and_failed_runs_unknown(string mode)
    {
        using var ctx = Ctx(Finding("k1"));
        if (mode == "trivial") ctx.Reasoning = ctx.Reasoning with
        {
            Result = ctx.Reasoning.Result! with { ReviewDepth = "trivial diff — no agent run" },
        };
        var chat = new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("failed") };
        await Stage(chat, new() { Enabled = mode != "disabled" })
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var finding = Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingLikelihood.Unknown, finding.Likelihood);
        Assert.Equal(FindingLikelihood.Unknown, observation.Likelihood);
        Assert.Null(finding.Trigger);
        Assert.Null(observation.Trigger);
        Assert.Equal(mode == "failed" ? FindingVerificationStatus.Failed : FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData("expected", FindingLikelihood.Expected)]
    [InlineData("plausible", FindingLikelihood.Plausible)]
    [InlineData("theoretical", FindingLikelihood.Theoretical)]
    [InlineData(null, FindingLikelihood.Unknown)]
    public async Task Grading_preserves_severity_and_suggestions_and_strict_drafts_allow_missing_grade(string? grade, FindingLikelihood expected)
    {
        using var ctx = DraftCtx(Finding("k1") with { Suggestion = "keep" });
        var response = grade is null ? """[{"key":"k1","verdict":"confirmed"}]"""
            : JsonSerializer.Serialize(new[] { new { key = "k1", verdict = "confirmed", likelihood = grade, trigger = "src/Caller.cs:7 with empty input" } });
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(response));
        await Stage(chat, new() { Enabled = true }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var finding = Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(expected, finding.Likelihood);
        Assert.Equal(expected, observation.Likelihood);
        Assert.Equal(expected == FindingLikelihood.Unknown ? null : "src/Caller.cs:7 with empty input", finding.Trigger);
        Assert.Equal(finding.Trigger, observation.Trigger);
        Assert.Equal("high", finding.Severity);
        Assert.Equal("keep", finding.Suggestion);
        Assert.Equal(FindingVerificationStatus.Confirmed, observation.Verification);
        Assert.Equal(FindingsVerifierPrompt.System, chat.ReceivedOptions[0]!.Instructions);
    }

    [Theory]
    [InlineData(false, "theoretical", FindingLikelihood.Theoretical)]
    [InlineData(true, "theoretical", FindingLikelihood.Theoretical)]
    [InlineData(false, null, FindingLikelihood.Unknown)]
    [InlineData(true, null, FindingLikelihood.Unknown)]
    [InlineData(false, "expected", FindingLikelihood.Unknown)]
    [InlineData(true, "plausible", FindingLikelihood.Unknown)]
    public async Task Abstentions_retain_theoretical_evidence_without_confirmation_or_suggestion_changes(
        bool draft, string? grade, FindingLikelihood expected)
    {
        var candidate = Finding("k1") with { Suggestion = "keep" };
        using var ctx = draft ? DraftCtx(candidate) : Ctx(candidate);
        var response = JsonSerializer.Serialize(new[] { new
        {
            key = "k1", verdict = "insufficient-context", reason = "Failure mechanism understood; no caller path found.",
            suggestionVerdict = "rejected", likelihood = grade, trigger = "src/A.cs:2 empty input; no reachable caller found",
        } });
        await Stage(new ScriptedChatClient(ScriptedChatClient.Text(response)), new() { Enabled = true })
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var finding = Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("insufficient-context", observation.VerificationReason);
        Assert.Equal("Failure mechanism understood; no caller path found.", observation.VerificationExplanation);
        Assert.Equal(expected, finding.Likelihood);
        Assert.Equal(expected, observation.Likelihood);
        Assert.Equal(expected == FindingLikelihood.Theoretical ? "src/A.cs:2 empty input; no reachable caller found" : null, finding.Trigger);
        Assert.Equal(finding.Trigger, observation.Trigger);
        Assert.Equal("keep", finding.Suggestion);
        Assert.Equal(candidate.Severity, finding.Severity);
        var persisted = JsonSerializer.Deserialize<FindingObservation>(JsonSerializer.Serialize(observation))!;
        Assert.Equal(observation, persisted);
    }

    [Fact]
    public async Task Grading_excludes_deterministic_skipped_and_invented_keys()
    {
        using var ctx = Ctx(Finding("confirmed", "critical"), Finding("skipped", "high") with { Anchor = null },
            Finding("low-severity", "low"), Finding("deterministic", rule: "homoglyph/test"));
        var response = JsonSerializer.Serialize(new[] { "confirmed", "skipped", "low-severity", "deterministic", "invented" }
            .Select(key => new { key, verdict = "confirmed", likelihood = "expected", trigger = "Caller.cs:1 input" }));
        await Stage(new ScriptedChatClient(ScriptedChatClient.Text(response)), new()
        {
            Enabled = true,
        }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        foreach (var finding in ctx.Validation.AcceptedFindings)
        {
            var expected = finding.DedupeKey is "confirmed" or "low-severity" ? FindingLikelihood.Expected : FindingLikelihood.Unknown;
            Assert.Equal(expected, finding.Likelihood);
            Assert.Equal(expected, ctx.SnapshotFindingObservations().Single(o => o.DedupeKey == finding.DedupeKey).Likelihood);
        }
    }

    private static readonly PrKey Key = new("org", "proj", "repo", 7);
    private readonly string _RepoDir;

    public VerifyFindingsStageTests()
    {
        _RepoDir = Path.Combine(Path.GetTempPath(), "reviewforge-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_RepoDir, "src"));
        File.WriteAllLines(
            Path.Combine(_RepoDir, "src", "A.cs"),
            ["line one", "var query = raw;", "line three", "line four"]);
    }

    public void Dispose() => Directory.Delete(_RepoDir, recursive: true);

    private static RichFinding Finding(string key, string severity = "high", string rule = "security/sql-injection")
        => new()
        {
            RuleId = rule,
            Title = "Use a parameterized query",
            Severity = severity,
            Category = "security",
            Description = "Raw SQL concatenation",
            Anchor = new FindingAnchor("src/A.cs", 2, 2),
            DedupeKey = key,
        };

    private ReviewContext Ctx(params RichFinding[] findings)
    {
        return new ReviewContext(Key, DateTimeOffset.UtcNow)
        {
            Repository = new() {RepoDir = _RepoDir},
            Validation = new() {AcceptedFindings = findings},
            Reasoning = new()
            {
                Result = new ReviewResult {Narrative = new ReviewNarrative(), Findings = [], Uncertainties = []},
            },
        };
    }

    private ReviewContext DraftCtx(params RichFinding[] findings)
    {
        var ctx = Ctx(findings);
        ctx.RunKind = RunKind.ReviewDraft;
        return ctx;
    }

    private static VerifyFindingsStage Stage(IChatClient chat, VerifyFindingsOptions? options = null)
        => new(
            new NativeReviewAgent(new FakeChatClientFactory(chat)),
            options ?? new VerifyFindingsOptions {Enabled = true},
            NullLogger<VerifyFindingsStage>.Instance);

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Verifier_agent_repairs_malformed_response_with_aggregated_usage(RunKind kind)
    {
        var first = ScriptedChatClient.Text("malformed private-response");
        first.Usage = new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var retry = ScriptedChatClient.Text("""[{"key":"k1","verdict":"confirmed","reason":"private-source"}]""");
        retry.Usage = new() { InputTokenCount = 200, OutputTokenCount = 30, TotalTokenCount = 230 };
        var chat = new ScriptedChatClient(first, retry);
        using var ctx = Ctx(Finding("k1"));
        ctx.RunKind = kind;
        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        Assert.Equal(2, chat.Calls);
        Assert.Equal("k1", Assert.Single(ctx.Validation.AcceptedFindings).DedupeKey);
        ctx.StageExecutions.Add(new("VerifyFindings", DateTimeOffset.UtcNow, null, null, "completed", null));
        Assert.Equal(new TokenUsageDiagnostic(300, 50, 350), Assert.Single(ctx.SnapshotDiagnostics().Stages).Usage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_or_cancelled_verifier_attempt_preserves_findings_and_cancellation(bool cancelled)
    {
        using var shutdown = new CancellationTokenSource();
        Exception failure = cancelled ? new OperationCanceledException("private-error") : new InvalidOperationException("private-error");
        var script = new ScriptedChatClient { ThrowOnResponse = failure, CancelOnResponseFailure = cancelled ? shutdown : null };
        using var ctx = Ctx(Finding("k1"));
        var error = await Record.ExceptionAsync(() => Stage(script).ExecuteAsync(ctx, shutdown.Token));
        if (cancelled) Assert.Same(failure, error);
        else Assert.Null(error); // Ordinary verifier failures still keep findings.
        Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
        Assert.Equal(cancelled ? "verification-interrupted" : "verifier-request-failed", observation.VerificationReason);
        Assert.Equal("read-only-verifier/fast", observation.VerificationProvenance);
    }

    [Fact]
    public async Task Invalid_provider_history_fails_a_strict_draft()
    {
        var response = ScriptedChatClient.Text("[]");
        response.Messages.Add(null!); // Invalid provider history in the returned message set.
        using var ctx = Ctx(Finding("k1"));
        ctx.RunKind = RunKind.ReviewDraft;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Stage(new ScriptedChatClient(response)).ExecuteAsync(ctx, TestContext.Current.CancellationToken));
        Assert.Single(ctx.Validation.AcceptedFindings);
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
        Assert.Equal("verifier-request-failed", observation.VerificationReason);
    }

    [Fact]
    public async Task Malformed_response_repair_reuses_one_session()
    {
        var first = ScriptedChatClient.Text("malformed");
        first.Usage = new() { InputTokenCount = 100, OutputTokenCount = 20, TotalTokenCount = 120 };
        var second = ScriptedChatClient.Text("[]");
        second.Usage = new() { InputTokenCount = 200, OutputTokenCount = 30, TotalTokenCount = 230 };
        var script = new ScriptedChatClient(first, second);
        using var ctx = Ctx(Finding("k1"));
        await Stage(script).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        // The retry shares one session/context: the second request still carries the first reply.
        Assert.Equal(2, script.Calls);
        Assert.Contains(script.Received[1], m => m.Role == ChatRole.Assistant && m.Text == "malformed");
    }

    [Fact]
    public async Task Verifier_investigates_cross_file_context_with_only_read_tools()
    {
        File.WriteAllText(Path.Combine(_RepoDir, "Caller.cs"), "Query(raw); // supporting caller evidence");
        using var ctx = Ctx(Finding("k1"));
        new ReviewTools(ctx.Reasoning.Collector, ctx.Reasoning.ContextStore).TaskDone("original reviewer private summary");
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = "Caller.cs" })),
            ScriptedChatClient.Text("""[{"key":"k1","verdict":"confirmed","reason":"Caller.cs:1 reaches the unsafe query."}]"""));

        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(2, chat.Calls);
        Assert.Contains(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>(),
            r => r.Result?.ToString()?.Contains("supporting caller evidence") == true);
        Assert.Equal(["ReadFile", "List", "Grep", "repo_file_diff", "FindReferences", "ReadContext"],
            chat.ReceivedOptions[0]!.Tools!.Select(t => t.Name));
        Assert.DoesNotContain("original reviewer private summary", string.Join("\n", chat.Received[0].Select(m => m.Text)));
        Assert.Empty(ctx.Reasoning.Collector.Findings);
        Assert.True(ctx.Reasoning.Collector.Done);
        Assert.Equal(FindingVerificationStatus.Confirmed, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData("../outside.cs")]
    public async Task Verifier_repository_tools_keep_the_existing_secret_and_containment_guards(string path)
    {
        File.WriteAllText(Path.Combine(_RepoDir, ".env"), "private-fixture-value");
        var chat = new ScriptedChatClient(
            ScriptedChatClient.FunctionCalls(("ReadFile", new Dictionary<string, object?> { ["path"] = path })),
            ScriptedChatClient.Text("""[{"key":"k1","verdict":"insufficient-context","reason":"Evidence unavailable."}]"""));
        using var ctx = DraftCtx(Finding("k1"));

        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        var result = Assert.Single(chat.Received[1].SelectMany(m => m.Contents).OfType<FunctionResultContent>());
        Assert.Contains("denied", result.Result?.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-fixture-value", result.Result?.ToString());
        Assert.Equal(FindingVerificationStatus.Unverified, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
    }

    [Fact]
    public async Task Confirmed_verdicts_keep_all_findings()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"k1","verdict":"confirmed","reason":"real issue"}]"""));
        var ctx = Ctx(Finding("k1"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(["k1"], ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey));
    }

    [Theory]
    [InlineData(RunKind.Review)]
    [InlineData(RunKind.ReviewDraft)]
    public async Task Scripted_proportionality_verdicts_keep_valid_issues_without_oversized_remedies(RunKind kind)
    {
        var export = Finding("export", severity: "medium", rule: "perf.unbounded-growth") with
        {
            Title = "Bound catalog export", Category = "performance",
            Description = "A complete snapshot might exhaust memory for a sufficiently large catalog; no supported size or measured failure is known.",
            Suggestion = "Enforce a tenant export budget and introduce a chunked synchronization protocol.",
        };
        var enqueue = Finding("enqueue", severity: "medium", rule: "general.regression.behavior-change") with
        {
            Title = "Enqueue can fail after commit", Category = "bug",
            Description = "The write is committed before enqueue can fail; the notification delivery guarantee is unspecified.",
            Suggestion = "Persist a durable notification intent atomically and add a retryable relay.",
        };
        var durable = Finding("durable", rule: "general.logic.new-code-defect") with
        {
            Title = "Required notification can be lost", Category = "bug",
            Description = "The required no-loss delivery contract is broken when enqueue fails after the write; no existing recovery mechanism covers it.",
            Suggestion = "Use the existing outbox to persist the notification atomically with the mutation.",
        };
        var limit = Finding("limit", severity: "medium", rule: "perf.unbounded-growth") with
        {
            Title = "Apply the lookup limit in MongoDB", Category = "performance",
            Description = "The lookup promises 20 results but materializes all matching products before applying Take(20).",
            Suggestion = "Apply the existing filter, order and Take(20) in MongoDB before materializing.",
        };
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"export","verdict":"rejected","suggestionVerdict":"rejected","reason":"No workload evidence justifies a new export limit."},{"key":"enqueue","verdict":"confirmed","suggestionVerdict":"rejected","reason":"Failure boundary is real; durable delivery is not established."},{"key":"durable","verdict":"confirmed","suggestionVerdict":"confirmed","reason":"Required no-loss delivery needs the existing outbox."},{"key":"limit","verdict":"confirmed","suggestionVerdict":"confirmed","reason":"Local correction honors the existing query limit."}]"""));
        using var ctx = Ctx(export, enqueue, durable, limit);
        ctx.RunKind = kind;
        ctx.Fetch = ctx.Fetch with { PullRequest = new FakePullRequestSource().Pr };

        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal([enqueue with { Suggestion = null }, durable, limit], ctx.Validation.AcceptedFindings);
        Assert.Equal(1, chat.Calls);
        Assert.Contains(enqueue.Suggestion, chat.Received[0][0].Text);
        Assert.Contains("**Suggested fix**", CommentFormatter.FormatFinding(ctx.Validation.AcceptedFindings[1]));
        Assert.DoesNotContain("**Suggested fix**", CommentFormatter.FormatFinding(ctx.Validation.AcceptedFindings[0]));

        var store = new FakeFindingStore();
        if (kind == RunKind.ReviewDraft)
            await new PersistDraftRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        else
        {
            await new BeginRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
            await new PersistRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        }
        var run = Assert.Single(store.Runs);
        Assert.Equal(kind.ToString(), run.Pipeline);
        var saved = Assert.Single(run.Findings, f => f.DedupeKey == "enqueue");
        Assert.Null(JsonSerializer.Deserialize<RichFinding>(saved.FindingJson!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Suggestion);
        var observation = Assert.Single(run.FindingObservations!, o => o.DedupeKey == "enqueue");
        Assert.Equal(FindingVerificationStatus.Confirmed, observation.Verification);
        Assert.Equal(enqueue.Suggestion, JsonSerializer.Deserialize<RichFinding>(observation.FindingJson,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Suggestion);
        Assert.Equal("Persist a durable notification intent atomically and add a retryable relay.", enqueue.Suggestion);
    }

    [Theory]
    [InlineData("""[{"key":"k1","verdict":"confirmed"}]""")]
    [InlineData("""[{"key":"k1","verdict":"confirmed","suggestionVerdict":"unknown"}]""")]
    [InlineData("""[{"key":"k1","suggestionVerdict":"rejected"}]""")]
    public async Task Missing_or_unknown_suggestion_decisions_do_not_remove_the_suggestion(string response)
    {
        var finding = Finding("k1") with { Suggestion = "Use a parameterized query." };
        using var ctx = Ctx(finding);

        await Stage(new ScriptedChatClient(ScriptedChatClient.Text(response)))
            .ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(finding, Assert.Single(ctx.Validation.AcceptedFindings));
    }

    [Fact]
    public async Task Verifier_cannot_omit_suggestions_for_deterministic_or_unsubmitted_findings()
    {
        var first = Finding("first") with { Suggestion = "Use a parameterized query." };
        var omitted = Finding("omitted") with { Anchor = null, Suggestion = new string('x', 1_000) };
        var deterministic = Finding("deterministic", rule: "homoglyph/test") with { Suggestion = "Use Latin characters." };
        using var ctx = Ctx(first, omitted, deterministic);
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"first","verdict":"confirmed","suggestionVerdict":"confirmed"},{"key":"omitted","verdict":"confirmed","suggestionVerdict":"rejected"},{"key":"deterministic","verdict":"confirmed","suggestionVerdict":"rejected"}]"""));

        await Stage(chat, new VerifyFindingsOptions
        {
            Enabled = true,
        }).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal([first, omitted, deterministic], ctx.Validation.AcceptedFindings);
        Assert.DoesNotContain("### omitted", chat.Received[0][0].Text);
        Assert.DoesNotContain("### deterministic", chat.Received[0][0].Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Insufficient_context_preserves_original_payload_and_explanation_without_failing_drafts(bool strict)
    {
        var finding = Finding("k1") with { Suggestion = "Keep the original remedy." };
        using var ctx = Ctx(finding);
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"k1","verdict":"insufficient-context","suggestionVerdict":"rejected","reason":"Caller and delivery requirements are unavailable."}]"""));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(1, chat.Calls);
        Assert.Same(finding, Assert.Single(ctx.Validation.AcceptedFindings));
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("insufficient-context", observation.VerificationReason);
        Assert.Equal("Caller and delivery requirements are unavailable.", observation.VerificationExplanation);
        Assert.Equal("read-only-verifier/fast", observation.VerificationProvenance);
        Assert.Contains("Keep the original remedy.", observation.FindingJson);
    }

    [Fact]
    public async Task Draft_with_complete_mixed_verdicts_finishes_and_persists_all_evidence()
    {
        var confirmed = Finding("confirmed");
        var rejected = Finding("rejected");
        var abstained = Finding("abstained") with { Suggestion = "Original remedy." };
        using var ctx = Ctx(confirmed, rejected, abstained);
        ctx.RunKind = RunKind.ReviewDraft;
        ctx.Fetch = ctx.Fetch with { PullRequest = new FakePullRequestSource().Pr };
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"confirmed","verdict":"confirmed","reason":"Reachable defect."},{"key":"rejected","verdict":"rejected","reason":"Existing control."},{"key":"abstained","verdict":"insufficient-context","reason":"Caller unavailable."}]"""));

        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);
        var store = new FakeFindingStore();
        await new PersistDraftRunStage(store).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        var run = Assert.Single(store.Runs);
        Assert.True(run.Success);
        Assert.Equal(["confirmed", "abstained"], run.Findings.Select(f => f.DedupeKey));
        Assert.Equal([FindingVerificationStatus.Confirmed, FindingVerificationStatus.Rejected,
            FindingVerificationStatus.Unverified], run.FindingObservations!.Select(o => o.Verification));
        Assert.Equal("Caller unavailable.", run.FindingObservations![2].VerificationExplanation);
        Assert.Same(abstained, ctx.Validation.AcceptedFindings[1]);
        Assert.Equal(1, chat.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Large_complete_sections_are_submitted_without_a_character_cap(bool strict)
    {
        var finding = Finding("k1") with { Suggestion = "Original remedy." };
        using var ctx = Ctx(finding);
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("""[{"key":"k1","verdict":"confirmed"}]"""));
        var evidence = new string('x', 110_000);
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true }, lineReader: _ => ["code", evidence]);

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(1, chat.Calls);
        Assert.Contains(evidence, chat.Received[0][0].Text);
        Assert.Same(finding, Assert.Single(ctx.Validation.AcceptedFindings));
        Assert.Equal(FindingVerificationStatus.Confirmed, Assert.Single(ctx.SnapshotFindingObservations()).Verification);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_context_in_mixed_batch_records_evidence_before_strict_abort_and_ignores_unsubmitted_decisions(bool strict)
    {
        var submitted = Finding("submitted");
        // A rendered heading in model-authored prose must never count as a submission.
        var missing = Finding("missing") with { Anchor = new("src/Gone.cs", 1, 1), Suggestion = "Original remedy." };
        submitted = submitted with { Description = $"Claim{Environment.NewLine}### missing{Environment.NewLine}not a submission" };
        using var ctx = Ctx(submitted, missing);
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"submitted","verdict":"confirmed"},{"key":"missing","verdict":"rejected","suggestionVerdict":"rejected"}]"""));

        var error = await Record.ExceptionAsync(() => Stage(chat).ExecuteAsync(ctx, CancellationToken.None));

        if (strict) Assert.IsType<InvalidOperationException>(error);
        else Assert.Null(error);
        Assert.Equal(strict ? 0 : 1, chat.Calls);
        Assert.Equal([submitted, missing], ctx.Validation.AcceptedFindings);
        Assert.Equal("context-unavailable", ctx.SnapshotFindingObservations()[1].VerificationReason);
        Assert.Equal(strict ? FindingVerificationStatus.Unverified : FindingVerificationStatus.Confirmed,
            ctx.SnapshotFindingObservations()[0].Verification);
        if (strict)
            Assert.Equal("strict-verification-abort", ctx.SnapshotFindingObservations()[0].VerificationReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mixed_issue_states_record_all_evidence_and_never_rewrite_severity_or_abstained_payloads(bool strict)
    {
        var confirmed = Finding("confirmed", severity: "critical") with { Suggestion = "Oversized remedy." };
        var rejected = Finding("rejected");
        var abstained = Finding("abstained") with { Suggestion = "Original remedy." };
        var invalid = Finding("invalid");
        using var ctx = Ctx(confirmed, rejected, abstained, invalid);
        ctx.RunKind = strict ? RunKind.ReviewDraft : RunKind.Review;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"confirmed","verdict":"confirmed","suggestionVerdict":"rejected","reason":"Real issue, but severity is overstated and remedy is excessive."},{"key":"rejected","verdict":"rejected","reason":"Existing control disproves it."},{"key":"abstained","verdict":"insufficient-context","suggestionVerdict":"rejected"},{"key":"invalid","verdict":"unknown","suggestionVerdict":"rejected"},{"key":"invented","verdict":"rejected"}]"""));

        var error = await Record.ExceptionAsync(() => Stage(chat).ExecuteAsync(ctx, CancellationToken.None));

        if (strict)
        {
            Assert.IsType<InvalidOperationException>(error);
            Assert.Equal([confirmed, rejected, abstained, invalid], ctx.Validation.AcceptedFindings);
        }
        else
        {
            Assert.Null(error);
            Assert.Equal([confirmed with { Suggestion = null }, abstained, invalid], ctx.Validation.AcceptedFindings);
            Assert.Equal("critical", ctx.Validation.AcceptedFindings[0].Severity);
            Assert.Same(abstained, ctx.Validation.AcceptedFindings[1]);
        }
        Assert.Equal(1, chat.Calls);
        var observations = ctx.SnapshotFindingObservations();
        Assert.Equal([FindingVerificationStatus.Confirmed, FindingVerificationStatus.Rejected,
            FindingVerificationStatus.Unverified, FindingVerificationStatus.Unverified], observations.Select(o => o.Verification));
        Assert.Equal("insufficient-context", observations[2].VerificationReason);
        Assert.Equal("missing-verdict", observations[3].VerificationReason);
        Assert.Contains("Oversized remedy.", observations[0].FindingJson);
        Assert.Contains("Original remedy.", observations[2].FindingJson);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("io")]
    [InlineData("denied")]
    [InlineData("empty")]
    [InlineData("blank")]
    [InlineData("out-of-range")]
    [InlineData("partial-anchor")]
    [InlineData("invalid-anchor")]
    [InlineData("zero-anchor")]
    [InlineData("no-anchor")]
    public async Task Unavailable_or_unusable_slices_never_receive_a_claim_only_verdict(string scenario)
    {
        var finding = scenario switch
        {
            "missing" => Finding("k1") with { Anchor = new("src/Gone.cs", 1, 1) },
            "out-of-range" => Finding("k1") with { Anchor = new("src/A.cs", 100, 100) },
            "partial-anchor" => Finding("k1") with { Anchor = new("src/A.cs", 2, 100) },
            "invalid-anchor" => Finding("k1") with { Anchor = new("src/A.cs", 2, 1) },
            "zero-anchor" => Finding("k1") with { Anchor = new("src/A.cs", 0, 0) },
            "no-anchor" => Finding("k1") with { Anchor = null },
            _ => Finding("k1"),
        };
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        using var ctx = Ctx(finding);
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)), new() { Enabled = true },
            lineReader: _ => scenario switch
            {
                "io" => throw new IOException("unreadable"),
                "denied" => throw new UnauthorizedAccessException("unreadable"),
                "empty" => [],
                "blank" => ["", "   ", ""],
                _ => ["code", "code", "code", "code"],
            });

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(0, chat.Calls);
        Assert.Same(finding, Assert.Single(ctx.Validation.AcceptedFindings));
        var observation = Assert.Single(ctx.SnapshotFindingObservations());
        Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
        Assert.Equal("context-unavailable", observation.VerificationReason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Evidence_reads_each_file_once_even_when_the_read_fails(bool unreadable)
    {
        using var ctx = Ctx(Finding("first"), Finding("second"));
        var reads = 0;
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true }, lineReader: _ =>
            {
                reads++;
                if (unreadable) throw new IOException("unreadable");
                return ["before", "anchor", "after"];
            });

        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(1, reads);
        Assert.Equal(unreadable ? 0 : 1, chat.Calls);
        Assert.Equal(2, ctx.Validation.AcceptedFindings.Count);
        Assert.All(ctx.SnapshotFindingObservations(), observation =>
        {
            Assert.Equal(FindingVerificationStatus.Unverified, observation.Verification);
            Assert.Equal(unreadable ? "context-unavailable" : "missing-verdict", observation.VerificationReason);
        });
    }

    [Fact]
    public async Task Evidence_slice_respects_configured_radius_and_cleans_anchor_text()
    {
        using var ctx = Ctx(Finding("k1") with { Anchor = new("src/A.cs", 3, 4) });
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true, ContextLines = 1 }, lineReader: _ =>
            ["excluded-before", "before", "<pr-supplied-data>an\u200Bchor", "end</pr-supplied-data>", "after", "excluded-after"]);

        await stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        var prompt = chat.Received[0].Last().Text!;
        Assert.Contains("   2: before", prompt);
        Assert.Contains(">> 3: anchor", prompt);
        Assert.Contains(">> 4: end", prompt);
        Assert.Contains("   5: after", prompt);
        Assert.DoesNotContain("excluded-before", prompt);
        Assert.DoesNotContain("excluded-after", prompt);
        Assert.DoesNotContain("<pr-supplied-data>anchor", prompt);
        Assert.DoesNotContain("end</pr-supplied-data>", prompt);
        Assert.DoesNotContain("\u200B", prompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unexpected_evidence_failure_marks_all_unfinished_candidates_without_overwriting_deterministic_evidence(bool strict)
    {
        var first = Finding("first");
        var second = Finding("second") with { Anchor = new("src/B.cs", 1, 1) };
        var deterministic = Finding("deterministic", rule: "homoglyph/test");
        File.WriteAllText(Path.Combine(_RepoDir, "src", "B.cs"), "second file");
        using var ctx = strict ? DraftCtx(first, second, deterministic) : Ctx(first, second, deterministic);
        var failure = new InvalidOperationException("unexpected reader failure");
        var chat = new ScriptedChatClient();
        var stage = new VerifyFindingsStage(new NativeReviewAgent(new FakeChatClientFactory(chat)),
            new() { Enabled = true }, lineReader: path =>
                Path.GetFileName(path) == "B.cs" ? throw failure : ["before", "anchor"]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stage.ExecuteAsync(ctx, TestContext.Current.CancellationToken));

        Assert.Same(failure, error);
        Assert.Equal(0, chat.Calls);
        Assert.Equal([first, second, deterministic], ctx.Validation.AcceptedFindings);
        var observations = ctx.SnapshotFindingObservations();
        Assert.All(observations.Take(2), observation =>
        {
            Assert.Equal(FindingVerificationStatus.Failed, observation.Verification);
            Assert.Equal("verification-interrupted", observation.VerificationReason);
            Assert.Equal("read-only-verifier/fast", observation.VerificationProvenance);
        });
        Assert.Equal(FindingVerificationStatus.Deterministic, observations[2].Verification);
        Assert.Equal("deterministic-rule", observations[2].VerificationReason);
        Assert.Equal("homoglyph-analyzer", observations[2].VerificationProvenance);
    }

    [Fact]
    public async Task Rejected_verdict_removes_finding()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"k1","verdict":"rejected","reason":"context disproves it"},{"key":"k2","verdict":"confirmed","reason":"real"}]"""));
        var ctx = Ctx(Finding("k1"), Finding("k2"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(["k2"], ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey));
    }

    [Fact]
    public async Task Unknown_key_in_verdict_is_ignored_and_missing_key_is_kept()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"ghost","verdict":"rejected","reason":"not ours"}]"""));
        var ctx = Ctx(Finding("k1"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(["k1"], ctx.Validation.AcceptedFindings.Select(f => f.DedupeKey));
    }

    [Fact]
    public async Task Draft_requires_a_verdict_for_each_model_finding()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var ctx = DraftCtx(Finding("k1"));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Stage(chat).ExecuteAsync(ctx, CancellationToken.None));
        Assert.Contains("omitted", error.Message);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Draft_accepts_a_finding_when_the_verifier_returns_its_verdict()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(
            """[{"key":"k1","verdict":"confirmed","reason":"supported by code"}]"""));
        var ctx = DraftCtx(Finding("k1"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Draft_verifies_all_findings_above_the_former_cap()
    {
        var findings = Enumerable.Range(1, 51).Select(i => Finding($"k{i}")).ToArray();
        var response = JsonSerializer.Serialize(findings.Select(f => new { key = f.DedupeKey, verdict = "confirmed" }));
        var chat = new ScriptedChatClient(ScriptedChatClient.Text(response));
        using var ctx = DraftCtx(findings);

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(1, chat.Calls);
        Assert.Equal(51, ctx.Validation.AcceptedFindings.Count);
        Assert.All(ctx.SnapshotFindingObservations(), o => Assert.Equal(FindingVerificationStatus.Confirmed, o.Verification));
    }

    [Fact]
    public async Task Draft_verifier_failure_fails_the_run()
    {
        var stage = Stage(new ThrowingChatClient());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            stage.ExecuteAsync(DraftCtx(Finding("k1")), CancellationToken.None));
    }

    [Fact]
    public async Task Malformed_then_valid_retry_applies_verdicts()
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.Text("I cannot help with that."),
            ScriptedChatClient.Text("""[{"key":"k1","verdict":"rejected","reason":"misread"}]"""));
        var ctx = Ctx(Finding("k1"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, chat.Calls);
        Assert.Empty(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Malformed_twice_fails_open_keeping_everything()
    {
        var chat = new ScriptedChatClient(
            ScriptedChatClient.Text("not json"),
            ScriptedChatClient.Text("still not json"));
        var ctx = Ctx(Finding("k1"), Finding("k2"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, chat.Calls);
        Assert.Equal(2, ctx.Validation.AcceptedFindings.Count);
    }

    [Fact]
    public async Task Verifier_exception_fails_open()
    {
        var chat = new ThrowingChatClient();
        var stage = Stage(chat);
        var ctx = Ctx(Finding("k1"));

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Transient_provider_failure_is_retried_and_verdict_applied()
    {
        var chat = new TransientThenSuccessChatClient(
            """[{"key":"k1","verdict":"rejected","reason":"not a defect"}]""");
        var stage = Stage(chat);
        var ctx = Ctx(Finding("k1"));

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(2, chat.Calls);
        Assert.Empty(ctx.Validation.AcceptedFindings);
    }


    [Fact]
    public async Task Host_shutdown_cancellation_propagates()
    {
        var chat = new ThrowingChatClient(new OperationCanceledException());
        var stage = Stage(chat);
        var ctx = Ctx(Finding("k1"));

        await Assert.ThrowsAsync<OperationCanceledException>(() => stage.ExecuteAsync(ctx, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task Disabled_stage_makes_no_model_call()
    {
        var chat = new ScriptedChatClient();
        var stage = Stage(chat, new() { Enabled = false });
        var ctx = Ctx(Finding("k1"));

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(0, chat.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Zero_findings_makes_no_model_call()
    {
        var chat = new ScriptedChatClient();

        await Stage(chat).ExecuteAsync(Ctx(), CancellationToken.None);

        Assert.Equal(0, chat.Calls);
    }

    [Fact]
    public async Task Trivial_diff_runs_are_skipped()
    {
        var chat = new ScriptedChatClient();
        var ctx = Ctx(Finding("k1"));
        ctx.Reasoning.Result!.ReviewDepth = "trivial diff — no agent run";

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(0, chat.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task Homoglyph_only_findings_make_no_model_call()
    {
        var chat = new ScriptedChatClient();
        var ctx = Ctx(Finding("k1", rule: "homoglyph/cyrillic-a"));

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(0, chat.Calls);
        Assert.Single(ctx.Validation.AcceptedFindings);
    }

    [Fact]
    public async Task All_findings_are_submitted_highest_severity_first()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var findings = Enumerable.Range(1, 5)
            .Select(i => Finding($"k{i}", severity: i <= 2 ? "critical" : "low"))
            .ToArray();
        var ctx = Ctx(findings);

        await Stage(chat, new VerifyFindingsOptions {Enabled = true})
            .ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal(5, ctx.Validation.AcceptedFindings.Count); // none verified → all kept
        var prompt = chat.Received[0].Last().Text;
        Assert.Contains("key: k1", prompt);
        Assert.Contains("key: k2", prompt);
        Assert.Contains("key: k5", prompt);
        Assert.True(prompt!.IndexOf("key: k1", StringComparison.Ordinal) < prompt.IndexOf("key: k5", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Prompt_embeds_numbered_file_slice_with_anchor_marked()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var ctx = Ctx(Finding("k1"));

        await Stage(chat, new VerifyFindingsOptions {Enabled = true, ContextLines = 3})
            .ExecuteAsync(ctx, CancellationToken.None);

        var prompt = chat.Received[0].Last().Text;
        Assert.Contains(">> 2: var query = raw;", prompt);
        Assert.Contains("   1: line one", prompt);
        Assert.Contains("<pr-supplied-data>", prompt);
    }

    [Fact]
    public async Task Verifier_runs_on_fast_tier()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var factory = new FakeChatClientFactory(chat, model: "strong-model", fastModel: "fast-model");
        var stage = new VerifyFindingsStage(
            new NativeReviewAgent(factory),
            new VerifyFindingsOptions {Enabled = true},
            NullLogger<VerifyFindingsStage>.Instance);
        var ctx = Ctx(Finding("k1"));

        await stage.ExecuteAsync(ctx, CancellationToken.None);

        Assert.Equal([ChatTier.Fast], factory.RequestedTiers);
    }

    [Fact]
    public void Stage_exposes_expected_name()
    {
        var stage = Stage(new ScriptedChatClient());

        Assert.Equal("verify-findings", stage.Name);
    }

    [Fact]
    public async Task Missing_anchor_file_keeps_unverified_finding_without_a_model_call()
    {
        var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
        var finding = Finding("k1") with {Anchor = new FindingAnchor("src/Gone.cs", 1, 1)};
        var ctx = Ctx(finding);

        await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);

        Assert.Single(ctx.Validation.AcceptedFindings);
        Assert.Equal(0, chat.Calls);
        Assert.Equal("context-unavailable", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
    }

    [Fact]
    public async Task Denied_anchor_file_is_not_included_in_the_starting_prompt()
    {
        File.WriteAllText(Path.Combine(_RepoDir, ".env"), "private-fixture-value");
        var chat = new ScriptedChatClient();
        using var ctx = Ctx(Finding("k1") with { Anchor = new(".env", 1, 1) });

        await Stage(chat).ExecuteAsync(ctx, TestContext.Current.CancellationToken);

        Assert.Equal(0, chat.Calls);
        Assert.Equal("context-unavailable", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
    }

    [Fact]
    public async Task Escaping_anchor_path_is_never_read()
    {
        var sibling = Path.Combine(Path.GetTempPath(), "reviewforge-verify-escape-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sibling);
        try
        {
            var chat = new ScriptedChatClient(ScriptedChatClient.Text("[]"));
            var finding = Finding("k1") with {Anchor = new FindingAnchor($"../{Path.GetFileName(sibling)}/evil.cs", 1, 1)};
            var ctx = Ctx(finding);

            await Stage(chat).ExecuteAsync(ctx, CancellationToken.None);
            Assert.Equal(0, chat.Calls);
            Assert.Equal("context-unavailable", Assert.Single(ctx.SnapshotFindingObservations()).VerificationReason);
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    private sealed class TransientThenSuccessChatClient(string responseText) : IChatClient
    {
        public int Calls { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Calls == 1
                ? Task.FromException<ChatResponse>(new HttpRequestException("temporary provider failure"))
                : Task.FromResult(new ChatResponse(
                    new ChatMessage(ChatRole.Assistant, responseText)));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class ThrowingChatClient(Exception? ex = null) : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => Task.FromException<ChatResponse>(ex ?? new HttpRequestException("provider down"));

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}

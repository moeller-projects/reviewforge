using System.Text.Json;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;
using Xunit;

namespace ReviewForge.Service.Tests;

public sealed class QualityBenchmarkTests
{
    [Theory]
    [InlineData("confirmed")]
    [InlineData("rejected")]
    public async Task Export_keeps_corrected_anchors_independent_of_the_verifier_verdict(string verdict)
    {
        using var fixture = new Fixture();
        var snapshot = fixture.Snapshot() with
        {
            Files = new() { ["Example.cs"] = "// frozen\nreturn 10 / count;\n" },
            Diff = "diff --git a/Example.cs b/Example.cs\n--- a/Example.cs\n+++ b/Example.cs\n@@ -1 +1,2 @@\n-return 0;\n+// frozen\n+return 10 / count;\n",
        };
        var reference = new QualityBenchmarkDriver.ReferenceEntry("expected", "mustFind", false,
            new("expected", "general.logic.new-code-defect", "Example.cs", 1, 1,
                "A zero divisor throws for the supported empty input.", "return 10 / count;", Verification: verdict));

        var result = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, [reference]));

        Assert.Equal("completed", result.Outcome);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("accepted", finding.Validation);
        Assert.Equal(verdict, finding.Verification);
        Assert.Equal(reference.Finding.RuleId, finding.RuleId);
        Assert.Equal(reference.Finding.Path, finding.Path);
        Assert.Equal(reference.Finding.Description, finding.Description);
        Assert.Equal(2, finding.StartLine);
        Assert.Equal(2, finding.EndLine);
        Assert.False(finding.AnchorDowngraded);
    }

    [Theory]
    [InlineData(ChangedFileType.Add)]
    [InlineData(ChangedFileType.Edit)]
    [InlineData(ChangedFileType.Rename)]
    [InlineData(ChangedFileType.Unknown)]
    public async Task Missing_post_change_files_are_rejected_before_pipeline_or_model_access(ChangedFileType changeType)
    {
        using var fixture = new Fixture();
        var snapshot = fixture.Snapshot() with
        {
            Files = new(),
            ChangedFiles = [new("Example.cs", changeType)],
        };
        var request = await fixture.Request(snapshot, []);
        var chat = new ScriptedChatClient(QualityBenchmarkDriver.ReviewScript([]));

        await Assert.ThrowsAsync<ArgumentException>(() => QualityBenchmarkDriver.RunAsync(request, scripted: chat));

        Assert.Equal(0, chat.Calls);
        Assert.False(Directory.Exists(request.WorkDir));
        Assert.False(File.Exists(request.OutputPath));
    }

    [Fact]
    public async Task Deleted_files_do_not_require_post_change_contents()
    {
        using var fixture = new Fixture();
        var snapshot = fixture.Snapshot() with
        {
            Files = new(),
            ChangedFiles = [new("Example.cs", ChangedFileType.Delete)],
            Diff = "diff --git a/Example.cs b/Example.cs\ndeleted file mode 100644\n--- a/Example.cs\n+++ /dev/null\n@@ -1 +0,0 @@\n-return 10 / count;\n",
        };

        var result = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, []));

        Assert.Equal("completed", result.Outcome);
        Assert.Empty(result.Findings);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(".reviewforge-lean")]
    [InlineData("docs/.reviewforge-lean")]
    [InlineData(".reviewforge-lean.example")]
    public async Task Lean_findings_are_available_without_repository_opt_in_in_the_real_draft_pipeline(string? marker)
    {
        using var fixture = new Fixture();
        var snapshot = fixture.Snapshot() with
        {
            Pr = fixture.Snapshot().Pr with { Description = "Reuse the existing name normalizer, including its whitespace handling." },
            WorkItems = [],
            Context = [],
            Files = new()
            {
                ["Example.cs"] = "return value.ToLowerInvariant();\n",
                ["Helpers.cs"] = "static string Normalize(string value) => value.Trim().ToLowerInvariant();\n",
            },
            Diff = "diff --git a/Example.cs b/Example.cs\n--- a/Example.cs\n+++ b/Example.cs\n@@ -1 +1 @@\n-return Normalize(value);\n+return value.ToLowerInvariant();\n",
        };
        if (marker is not null) snapshot.Files[marker] = "";
        var reference = new QualityBenchmarkDriver.ReferenceEntry("reuse", "mustFind", false,
            new("reuse", "lean.reuse-existing", "Example.cs", 1, 1,
                "Input ' Ada ' now retains whitespace, unlike Normalize at Helpers.cs:1, so names no longer use the required canonical form.",
                "return value.ToLowerInvariant();", Severity: "low", Category: "style"));
        var source = new FakePullRequestSource();
        var git = new FakeGitOps();

        var result = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, [reference]), source, git);

        Assert.Equal("completed", result.Outcome);
        var finding = Assert.Single(result.Findings);
        Assert.Equal(reference.Finding.RuleId, finding.RuleId);
        Assert.Equal("accepted", finding.Validation);
        Assert.Equal("confirmed", finding.Verification);
        var expected = new ReviewForge.Core.Reasoning.Rules.RuleBookComposer().Compose(["Example.cs"], []);
        Assert.Equal(expected.VersionHash, result.RulebookHash);
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.GeneralComments);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Votes);
        Assert.Empty(git.Commits);
        Assert.Empty(git.PushAttempts);
    }

    [Fact]
    public async Task Frozen_corpus_runs_through_the_real_draft_pipeline_without_external_writes()
    {
        var paths = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "QualityCases"), "*.json");
        Assert.NotEmpty(paths);
        foreach (var path in paths)
        {
            using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
            var root = document.RootElement;
            var snapshot = root.GetProperty("input").Deserialize<QualityBenchmarkDriver.Snapshot>(QualityBenchmarkDriver.Json)!;
            var references = root.GetProperty("expected").Deserialize<QualityBenchmarkDriver.ReferenceEntry[]>(QualityBenchmarkDriver.Json)!;
            using var fixture = new Fixture();
            var request = (await fixture.Request(snapshot, references)) with { CaseId = root.GetProperty("id").GetString()! };
            var source = new FakePullRequestSource();
            var git = new FakeGitOps();

            var result = await QualityBenchmarkDriver.RunAsync(request, source, git);

            Assert.Equal("completed", result.Outcome);
            Assert.Equal(request.CaseId, result.CaseId);
            Assert.Equal(references.Count(r => r.Expect == "mustFind" || r.Emit), result.Findings.Length);
            Assert.All(result.Findings, finding =>
            {
                Assert.Equal("accepted", finding.Validation);
                Assert.Equal("confirmed", finding.Verification);
            });
            foreach (var reference in references.Where(r => r.Expect == "mustFind" || r.Emit))
            {
                var actual = Assert.Single(result.Findings, f => f.RuleId == reference.Finding.RuleId
                    && f.Path == reference.Finding.Path && f.Description == reference.Finding.Description);
                Assert.Equal(reference.Finding.Duplicate, actual.Duplicate);
            }
            Assert.Empty(source.PostedFindings);
            Assert.Empty(source.GeneralComments);
            Assert.Empty(source.Replies);
            Assert.Empty(source.StatusChanges);
            Assert.Empty(source.Votes);
            Assert.Empty(git.Commits);
            Assert.Empty(git.PushAttempts);
        }
    }

    [Fact]
    public async Task Run_requested_frozen_draft()
    {
        if (Environment.GetEnvironmentVariable("REVIEWFORGE_QUALITY_REQUEST") is { Length: > 0 } requestPath)
        {
            var externalRequest = JsonSerializer.Deserialize<QualityBenchmarkDriver.Request>(
                await File.ReadAllBytesAsync(requestPath, TestContext.Current.CancellationToken), QualityBenchmarkDriver.Json)!;
            await QualityBenchmarkDriver.RunAsync(externalRequest);
            Assert.True(File.Exists(externalRequest.OutputPath));
            return;
        }

        // Scripted runs prove plumbing and isolation, never empirical review accuracy.
        using var fixture = new Fixture();
        var snapshot = fixture.Snapshot();
        var reference = new QualityBenchmarkDriver.ReferenceEntry("expected", "mustFind", false,
            new("expected", "general.logic.new-code-defect", "Example.cs", 1, 1,
                "A zero divisor throws for the supported empty input.", "return 10 / count;"));
        var request = await fixture.Request(snapshot, [reference]);
        var source = new FakePullRequestSource();
        var git = new FakeGitOps();
        var result = await QualityBenchmarkDriver.RunAsync(request, source, git);
        Assert.Equal("completed", result.Outcome);
        var finding = Assert.Single(result.Findings);
        Assert.Equal("accepted", finding.Validation);
        Assert.Equal("confirmed", finding.Verification);
        Assert.Equal("plausible", finding.Likelihood);
        Assert.False(finding.Duplicate);
        Assert.Equal(QualityBenchmarkDriver.Hash(await File.ReadAllBytesAsync(request.SnapshotPath, TestContext.Current.CancellationToken)), result.SnapshotHash);
        Assert.All(result.Models.Values, model => Assert.Equal("scripted-reference", model));
        Assert.All(result.TemplateHashes.Values, hash => Assert.Equal(64, hash.Length));
        Assert.NotEqual(QualityBenchmarkDriver.Hash(System.Text.Encoding.UTF8.GetBytes(
            ReviewForge.Core.Reasoning.FindingsVerifierPrompt.System)), result.TemplateHashes["verification"]);
        Assert.Equal(64, result.SettingsHash.Length);
        Assert.Null(result.Metrics.InputTokens);
        Assert.Null(result.Metrics.OutputTokens);
        Assert.Null(result.Metrics.CostUsd);
        Assert.Equal(snapshot.Pr, source.Pr);
        Assert.Equal(snapshot.User, source.User);
        Assert.Equal(snapshot.WorkItems, source.WorkItems);
        Assert.Equal(snapshot.ChangedFiles, source.ChangedFiles);
        Assert.Equal(snapshot.Diff, git.Diff);
        Assert.Equal(snapshot.Files["Example.cs"], await File.ReadAllTextAsync(Path.Combine(git.RepoDir, "Example.cs"), TestContext.Current.CancellationToken));
        var store = new SqliteFindingStore(QualityBenchmarkDriver.ConnectionString(request.WorkDir));
        var runs = await store.GetRecentRunsAsync(new("frozen", "benchmark", "repository", snapshot.Pr.Id), 10, CancellationToken.None);
        var persisted = await store.GetRunAsync(Assert.Single(runs).Id, CancellationToken.None);
        Assert.NotNull(persisted);
        Assert.True(persisted.Success);
        Assert.Equal(nameof(RunKind.ReviewDraft), persisted.Pipeline);
        Assert.Single(persisted.Findings);
        Assert.Single(persisted.FindingObservations!);
        Assert.Null(await store.GetLastCompletedRunAsync(persisted.Pr, CancellationToken.None));
        Assert.Empty(source.PostedFindings);
        Assert.Empty(source.PostedFindingBodies);
        Assert.Empty(source.GeneralComments);
        Assert.Empty(source.Replies);
        Assert.Empty(source.StatusChanges);
        Assert.Empty(source.Votes);
        Assert.Empty(git.Commits);
        Assert.Empty(git.PushAttempts);
        Assert.Empty(git.Pushes);
        using (var exported = JsonDocument.Parse(await File.ReadAllBytesAsync(request.OutputPath, TestContext.Current.CancellationToken)))
        {
            Assert.Equal(11, exported.RootElement.EnumerateObject().Count());
            Assert.Equal(11, exported.RootElement.GetProperty("findings")[0].EnumerateObject().Count());
            Assert.DoesNotContain("snippet", exported.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }

        var clean = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, [reference with { Expect = "mustNotPost" }]));
        Assert.Equal("completed", clean.Outcome);
        Assert.Empty(clean.Findings);
        Assert.Equal(result.SettingsHash, clean.SettingsHash);
        Assert.Equal(result.RulebookHash, clean.RulebookHash);
        Assert.Equal(result.TemplateHashes.ToArray(), clean.TemplateHashes.ToArray());

        var rejected = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot,
            [reference with { Finding = reference.Finding with { Snippet = "nonexistent_code();" } }]));
        Assert.Equal("completed", rejected.Outcome);
        Assert.Equal("rejected", Assert.Single(rejected.Findings).Validation);
        Assert.Equal("unverified", rejected.Findings[0].Verification);
        var verifierRejected = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot,
            [reference with { Expect = "mustNotPost", Emit = true, Finding = reference.Finding with { Verification = "rejected" } }]));
        Assert.Equal("accepted", Assert.Single(verifierRejected.Findings).Validation);
        Assert.Equal("rejected", verifierRejected.Findings[0].Verification);
        var weak = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot,
            [reference with { Finding = reference.Finding with { Snippet = ";" } }]));
        Assert.True(Assert.Single(weak.Findings).AnchorDowngraded);
        var shifted = snapshot with
        {
            Files = new() { ["Example.cs"] = "// frozen\nreturn 10 / count;\n" },
            Diff = "diff --git a/Example.cs b/Example.cs\n--- a/Example.cs\n+++ b/Example.cs\n@@ -1 +1,2 @@\n-return 0;\n+// frozen\n+return 10 / count;\n",
        };
        var corrected = await QualityBenchmarkDriver.RunAsync(await fixture.Request(shifted, [reference]));
        Assert.Equal(2, Assert.Single(corrected.Findings).StartLine);
        Assert.Equal(2, corrected.Findings[0].EndLine);

        var discussed = snapshot with { Threads = [new(7, null, ReviewThreadStatus.Active,
            [new ThreadComment("human", "Reviewer", ThreadCommentOrigin.Human, "Already reported the division.", DateTimeOffset.UtcNow)])] };
        var duplicate = await QualityBenchmarkDriver.RunAsync(await fixture.Request(discussed,
            [reference with { Finding = reference.Finding with { Duplicate = true } }]));
        Assert.True(Assert.Single(duplicate.Findings).Duplicate);

        var failureRequest = await fixture.Request(snapshot, [reference]);
        var failed = await QualityBenchmarkDriver.RunAsync(failureRequest,
            scripted: new ScriptedChatClient { ThrowOnResponse = new InvalidOperationException("secret must not escape") });
        Assert.Equal("failed", failed.Outcome);
        Assert.DoesNotContain("secret must not escape", await File.ReadAllTextAsync(failureRequest.OutputPath, TestContext.Current.CancellationToken));
        var verifierFailure = new ScriptedChatClient(QualityBenchmarkDriver.ReviewScript([reference]))
        {
            ThrowOnResponse = new InvalidOperationException("private verifier failure"), ThrowOnResponseAfterCalls = 3,
        };
        var failedVerification = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, [reference]), scripted: verifierFailure);
        Assert.Equal("failed", failedVerification.Outcome);
        Assert.Equal("failed", Assert.Single(failedVerification.Findings).Verification);
        var metadataClient = new ScriptedChatClient();
        var metadataFailure = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot with
        {
            Files = new() { ["Example.cs"] = snapshot.Files["Example.cs"], ["Missing.cs"] = "return 0;\n" },
            ChangedFiles = [new("Missing.cs", ChangedFileType.Edit)],
        }, []), scripted: metadataClient);
        Assert.Equal("failed", metadataFailure.Outcome);
        Assert.Equal(0, metadataClient.Calls);
        var timedOut = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, []),
            scripted: new ScriptedChatClient { ThrowOnResponse = new OperationCanceledException() });
        Assert.Equal("timeout", timedOut.Outcome);
        var budget = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot, []),
            scripted: new ScriptedChatClient(ScriptedChatClient.Text("unfinished")));
        Assert.Equal("budget-exhausted", budget.Outcome);
        var overridePath = fixture.NextPath();
        await File.WriteAllTextAsync(overridePath, "Frozen system prompt override.", TestContext.Current.CancellationToken);
        var overrideRequest = (await fixture.Request(snapshot, [])) with { ReviewPromptPath = overridePath, Arm = "candidate" };
        var overridden = await QualityBenchmarkDriver.RunAsync(overrideRequest);
        Assert.Equal(result.SettingsHash, overridden.SettingsHash);
        Assert.Equal(result.RulebookHash, overridden.RulebookHash);
        Assert.NotEqual(result.TemplateHashes["review"], overridden.TemplateHashes["review"]);
        Assert.Equal(result.TemplateHashes["verification"], overridden.TemplateHashes["verification"]);
        Assert.Equal(result.TemplateHashes["comparison"], overridden.TemplateHashes["comparison"]);
        var sanitized = await QualityBenchmarkDriver.RunAsync(await fixture.Request(snapshot,
            [reference with { Finding = reference.Finding with { Description = "token=private-value causes the observed failure." } }]));
        Assert.DoesNotContain("private-value", Assert.Single(sanitized.Findings).Description);

        foreach (var path in new[] { "../escape.cs", "/absolute.cs", "C:/absolute.cs", ".env", ".git/config", "secret.pem", "nested/../../escape.cs" })
        {
            var unsafeRequest = await fixture.Request(snapshot with { Files = new() { [path] = "denied" } }, []);
            await Assert.ThrowsAsync<ArgumentException>(() => QualityBenchmarkDriver.RunAsync(unsafeRequest));
            Assert.False(File.Exists(unsafeRequest.OutputPath));
        }
        var live = request with { Provider = "openai", ReferencePath = "must-not-be-read", WorkDir = fixture.NextPath(), OutputPath = fixture.NextPath() };
        await Assert.ThrowsAsync<ArgumentException>(() => QualityBenchmarkDriver.RunAsync(live));
        await Assert.ThrowsAsync<ArgumentException>(() => QualityBenchmarkDriver.RunAsync(live with { AllowLive = true, Model = null }));
        await Assert.ThrowsAsync<ArgumentException>(() => QualityBenchmarkDriver.RunAsync(live with { AllowLive = true, Model = "explicit", FastModel = null }));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _Root = Path.Combine(Path.GetTempPath(), "reviewforge-quality-" + Guid.NewGuid().ToString("N"));
        private int _Next;
        public string NextPath() => Path.Combine(_Root, (++_Next).ToString());

        public QualityBenchmarkDriver.Snapshot Snapshot() => new(
            new(42, "Guard empty input", "Frozen synthetic input", "frozen-head", "frozen-base", "https://example.invalid/repository", false, "creator", "Author"),
            new("bot", "ReviewForge"),
            [new(1, "Empty inputs return zero", "Bug", "Must not throw", "No division by zero", "Active")],
            [], new() { ["Example.cs"] = "return 10 / count;\n" },
            "diff --git a/Example.cs b/Example.cs\n--- a/Example.cs\n+++ b/Example.cs\n@@ -1 +1 @@\n-return 0;\n+return 10 / count;\n",
            [new("Example.cs", ChangedFileType.Edit)], new() { ["frozen-note"] = "Empty input is supported." });

        public async Task<QualityBenchmarkDriver.Request> Request(QualityBenchmarkDriver.Snapshot snapshot,
            QualityBenchmarkDriver.ReferenceEntry[] entries)
        {
            Directory.CreateDirectory(_Root);
            var snapshotPath = NextPath();
            var referencePath = NextPath();
            await File.WriteAllBytesAsync(snapshotPath, JsonSerializer.SerializeToUtf8Bytes(snapshot, QualityBenchmarkDriver.Json));
            await File.WriteAllBytesAsync(referencePath, JsonSerializer.SerializeToUtf8Bytes(entries, QualityBenchmarkDriver.Json));
            return new("offline", snapshotPath, referencePath, NextPath(), NextPath(), "current", 1, "scripted", null, null, false, null);
        }

        public void Dispose() => Directory.Delete(_Root, recursive: true);
    }
}

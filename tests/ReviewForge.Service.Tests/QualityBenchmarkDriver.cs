using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.AI;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Workspaces;
using ReviewForge.Infrastructure.Chat;
using ReviewForge.Infrastructure.Codex;
using ReviewForge.Infrastructure.Persistence;
using ReviewForge.Testing;

namespace ReviewForge.Service.Tests;

// A frozen-input integration instrument, not an accuracy oracle or a second review engine.
internal static class QualityBenchmarkDriver
{
    internal static readonly JsonSerializerOptions Json = CreateJson();
    private const int TimeoutSeconds = 240;

    internal sealed record Request(string CaseId, string SnapshotPath, string? ReferencePath, string OutputPath,
        string WorkDir, string Arm, int Repetition, string Provider, string? Model, string? FastModel,
        bool AllowLive, string? ReviewPromptPath);
    internal sealed record Snapshot(PullRequest Pr, CurrentUser User, WorkItem[] WorkItems, ReviewThread[] Threads,
        Dictionary<string, string> Files, string Diff, ChangedFile[] ChangedFiles, Dictionary<string, string> Context);
    internal sealed record ReferenceEntry(string Id, string Expect, bool Emit, FindingInput Finding);
    internal sealed record FindingInput(string Id, string RuleId, string Path, int StartLine, int EndLine,
        string Description, string? Snippet = null, string? Title = null, string? Severity = null,
        string? Category = null, string? Verification = null, string? Likelihood = null,
        bool Duplicate = false, bool AnchorDowngraded = false);
    internal sealed record FindingOutput(string Id, string RuleId, string Path, int StartLine, int EndLine,
        string Description, string Validation, string Verification, string Likelihood, bool Duplicate, bool AnchorDowngraded);
    internal sealed record Metrics(long? InputTokens, long? OutputTokens, decimal? CostUsd, long DurationMs);
    internal sealed record RunOutput(string CaseId, string Arm, int Repetition, string Outcome, string SnapshotHash,
        Dictionary<string, string> Models, string SettingsHash, string RulebookHash,
        Dictionary<string, string> TemplateHashes, Metrics Metrics, FindingOutput[] Findings);

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string Hash(string text) => Hash(Encoding.UTF8.GetBytes(text));
    internal static string ConnectionString(string workDir)
        => new SqliteConnectionStringBuilder("Pooling=False") { DataSource = Path.Combine(workDir, "benchmark.db") }.ToString();

    internal static async Task<RunOutput> RunAsync(Request request, FakePullRequestSource? source = null,
        FakeGitOps? git = null, ScriptedChatClient? scripted = null)
    {
        ValidateRequest(request); // Live opt-in and explicit models precede all factory/auth/reference access.
        var snapshotBytes = await File.ReadAllBytesAsync(request.SnapshotPath);
        var snapshot = JsonSerializer.Deserialize<Snapshot>(snapshotBytes, Json)
            ?? throw new ArgumentException("Missing frozen snapshot.");
        ValidateSnapshot(snapshot);
        var references = request.Provider == "scripted"
            ? JsonSerializer.Deserialize<ReferenceEntry[]>(await File.ReadAllBytesAsync(request.ReferencePath!), Json)
                ?? throw new ArgumentException("Missing scripted references.")
            : [];
        if (references.Any(r => r.Expect is not ("mustFind" or "mustNotPost") || r.Finding is null))
            throw new ArgumentException("Invalid scripted reference.");

        Directory.CreateDirectory(request.WorkDir);
        Directory.CreateDirectory(Path.Combine(request.WorkDir, "findings"));
        source ??= new FakePullRequestSource();
        source.Pr = snapshot.Pr;
        source.User = snapshot.User;
        source.WorkItems = [.. snapshot.WorkItems];
        source.Threads = [.. snapshot.Threads];
        source.ChangedFiles = [.. snapshot.ChangedFiles];
        git ??= new FakeGitOps();
        git.Diff = snapshot.Diff;
        git.MergeBaseSha = snapshot.Pr.TargetCommitSha;
        var key = new PrKey("frozen", "benchmark", "repository", snapshot.Pr.Id);
        var fs = new FakeWorkspaceFs();
        // Use the real pool's path computation; FakeGitOps returns the requested clone path, not its RepoDir property.
        var layout = new RepoCheckoutPool(git, fs, request.WorkDir);
        git.RepoDir = layout.CheckoutPath(key.RepositoryId, snapshot.Pr.SourceCommitSha);
        if (PathSafety.IsContainedReal(git.RepoDir, Path.GetFullPath(request.OutputPath))
            || string.Equals(Path.GetFullPath(request.OutputPath), Path.GetFullPath(Path.Combine(request.WorkDir, "benchmark.db")), RepoPath.PathComparison))
            throw new ArgumentException("Output must not overwrite the frozen checkout or database.");
        Materialize(snapshot.Files, git.RepoDir);
        var review = new ReviewOptions
        {
            TrivialDiffSkipEnabled = false,
            MaxIterations = 30,
            PromptOverridePath = request.ReviewPromptPath,
        };
        var verification = new VerifyFindingsOptions { Enabled = true };
        IChatClientFactory factory;
        var generatedScript = request.Provider == "scripted" && scripted is null;
        if (request.Provider == "scripted")
        {
            scripted ??= new ScriptedChatClient(ReviewScript(references));
            factory = new FakeChatClientFactory(scripted, "scripted-reference", "scripted-reference");
        }
        else
        {
            factory = new ChatClientFactory(new ChatProviderOptions
            {
                Provider = request.Provider == "openai" ? ChatProviderKind.OpenAi : ChatProviderKind.OpenAiCodex,
                Models = new() { Full = new() { Model = request.Model! }, Fast = new() { Model = request.FastModel! } },
            });
        }
        using var lifetime = factory as IDisposable;
        var agent = new NativeReviewAgent(factory);
        var rulebook = agent.ComposeRuleBook(snapshot.ChangedFiles.Select(f => RepoPath.Normalize(f.Path)).ToArray(),
            Directory.GetFiles(git.RepoDir, "*", SearchOption.TopDirectoryOnly));
        var templates = new Dictionary<string, string>
        {
            ["review"] = Hash(SystemPromptComposer.Compose(review.PromptOverridePath, rulebook)),
            ["verification"] = VerificationTemplateHash(),
            ["comparison"] = Hash(ScribanTextTemplateRenderer.Default.Render("Prompts/compare-findings")),
        };
        var models = new Dictionary<string, string>
        {
            ["review"] = Model(ChatTier.Full), ["verification"] = Model(ChatTier.Fast), ["comparison"] = Model(ChatTier.Fast),
        };
        string Model(ChatTier tier) => request.Provider == "scripted" ? factory.ModelName(tier)
            : request.Provider + ":" + factory.ModelName(tier);
        using var ctx = new ReviewContext(key, DateTimeOffset.UtcNow) { RunKind = RunKind.ReviewDraft };
        foreach (var (name, value) in snapshot.Context) ctx.Reasoning.ContextStore.Put(name, value);
        var store = new SqliteFindingStore(ConnectionString(request.WorkDir));
        var builder = PipelineBuilderTestFactory.Create(source, store, git, factory, request.WorkDir,
            review: review, verifyFindings: verification);
        var progress = generatedScript ? new ScriptProgress(scripted!, ctx, references) : null;
        var pipeline = builder.Build(RunKind.ReviewDraft,
            new ReviewRequest(ctx.RunId, key, ctx.StartedAt, Kind: RunKind.ReviewDraft), ctx, progress);
        var expectedStages = new[] { "FetchPrContext", "ReviewGate", "BeginDraftRun", "PrepareRepository", "ClassifyRun",
            "EnrichContext", "ExecuteReasoning", "ValidateFindings", "VerifyFindings", "CompareFindings", "PersistDraftRun" };
        if (!ctx.PlannedStages.SequenceEqual(expectedStages))
            throw new InvalidOperationException("Benchmark must use only the frozen draft pipeline.");
        var outcome = "failed";
        var elapsed = Stopwatch.StartNew();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        try
        {
            await new SqliteDatabaseInitializer(ConnectionString(request.WorkDir)).InitializeAsync(timeout.Token);
            await pipeline.RunAsync(ctx, timeout.Token);
            outcome = ctx.Terminated ? "failed" : ctx.Reasoning.Collector.Done ? "completed" : "budget-exhausted";
        }
        catch (Exception error)
        {
            // Deliberately export only a stable outcome, never exception text, requests, auth or model messages.
            outcome = IsTimeout(error) ? "timeout" : "failed";
        }
        elapsed.Stop();
        RequireNoExternalWrites(source, git);
        if (ctx.Repository.RepoDir is { } actual && !string.Equals(Path.GetFullPath(actual), git.RepoDir, StringComparison.Ordinal))
            throw new InvalidOperationException("Pipeline did not use the frozen checkout.");
        foreach (var (path, contents) in snapshot.Files)
            if (await File.ReadAllTextAsync(new RepoPathGuard(git.RepoDir).Resolve(path, out _)!) != contents)
                throw new InvalidOperationException("Draft changed a frozen source file.");
        var usage = ctx.SnapshotDiagnostics().Stages.Select(s => s.Usage).Where(u => u is not null).ToArray();
        long? Sum(Func<TokenUsageDiagnostic, long?> select)
            => usage.Length == 0 || usage.Any(u => select(u!) is null) ? null : usage.Sum(u => select(u!)!.Value);
        var output = new RunOutput(request.CaseId, request.Arm, request.Repetition, outcome, Hash(snapshotBytes), models,
            SettingsHash(review, verification), ctx.DiagnosticRuleBookVersion ?? rulebook.VersionHash, templates,
            new(Sum(u => u.InputTokens), Sum(u => u.OutputTokens), null, elapsed.ElapsedMilliseconds), Project(ctx));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(request.OutputPath))!);
        await File.WriteAllBytesAsync(request.OutputPath, JsonSerializer.SerializeToUtf8Bytes(output, Json));
        return output;
    }

    private static void ValidateRequest(Request request)
    {
        if (string.IsNullOrWhiteSpace(request.CaseId) || request.Arm is not ("current" or "candidate") || request.Repetition < 1
            || string.IsNullOrWhiteSpace(request.SnapshotPath) || string.IsNullOrWhiteSpace(request.OutputPath)
            || string.IsNullOrWhiteSpace(request.WorkDir) || request.Provider is not ("scripted" or "openai" or "openai-codex"))
            throw new ArgumentException("Invalid benchmark request.");
        if (request.Provider == "scripted" ? string.IsNullOrWhiteSpace(request.ReferencePath)
            : !request.AllowLive || string.IsNullOrWhiteSpace(request.Model) || string.IsNullOrWhiteSpace(request.FastModel))
            throw new ArgumentException("Scripted references or explicit live opt-in and models are required.");
        if (request.Provider != "scripted")
        {
            foreach (var model in new[] { request.Model!, request.FastModel! })
                if (model.Contains(':') && !model.StartsWith(request.Provider + ":", StringComparison.Ordinal))
                    throw new ArgumentException("Model routing prefix must match the pinned provider.");
            if (Environment.GetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable) == "1")
                throw new ArgumentException("Wire logging is forbidden for benchmarks.");
        }
        if (File.Exists(request.WorkDir) || (Directory.Exists(request.WorkDir) && Directory.EnumerateFileSystemEntries(request.WorkDir).Any())
            || File.Exists(request.OutputPath))
            throw new ArgumentException("Benchmark workspace and output must be fresh.");
        if (request.ReviewPromptPath is not null && !File.Exists(request.ReviewPromptPath))
            throw new ArgumentException("Review prompt override does not exist.");
    }

    private static void ValidateSnapshot(Snapshot snapshot)
    {
        if (snapshot.Pr is null || snapshot.User is null || snapshot.Files is null || snapshot.WorkItems is null
            || snapshot.Threads is null || snapshot.ChangedFiles is null || snapshot.Context is null || snapshot.Diff is null
            || snapshot.Pr.Id < 1 || string.IsNullOrWhiteSpace(snapshot.Pr.SourceCommitSha)
            || string.IsNullOrWhiteSpace(snapshot.Pr.TargetCommitSha) || string.IsNullOrWhiteSpace(snapshot.Pr.CloneUrl))
            throw new ArgumentException("Invalid frozen snapshot.");
        if (snapshot.ChangedFiles.Any(f => f is null || !Enum.IsDefined(f.ChangeType))
            || snapshot.Threads.Any(t => t is null || !Enum.IsDefined(t.Status) || t.Comments is null
                || t.Comments.Any(c => c is null || !Enum.IsDefined(c.Origin) || c.Text is null)))
            throw new ArgumentException("Invalid frozen file or discussion metadata.");
        // Validate every materialized and provider path before writing even the first file.
        var guard = new RepoPathGuard(Path.GetTempPath());
        foreach (var path in snapshot.Files.Keys.Concat(snapshot.ChangedFiles.Select(f => f.Path)))
            if (string.IsNullOrWhiteSpace(path) || path.Contains(':') || path.StartsWith('/') || path.StartsWith('\\')
                || path.Replace('\\', '/').Split('/').Any(p => p is "" or "." or "..")
                || guard.IsDenied(path.Replace('\\', '/')))
                throw new ArgumentException("Frozen snapshot contains an unsafe repository path.");
        if (snapshot.Files.Values.Any(v => v is null) || snapshot.Context.Any(p => string.IsNullOrWhiteSpace(p.Key) || p.Value is null))
            throw new ArgumentException("Invalid frozen file or context entry.");
        var files = snapshot.Files.Keys.Select(RepoPath.Normalize).ToHashSet(RepoPath.PathComparer);
        if (snapshot.ChangedFiles.Any(f => f.ChangeType != ChangedFileType.Delete && !files.Contains(RepoPath.Normalize(f.Path))))
            throw new ArgumentException("Frozen snapshot is missing post-change contents for a changed file.");
    }

    private static void Materialize(Dictionary<string, string> files, string repo)
    {
        Directory.CreateDirectory(repo);
        var guard = new RepoPathGuard(repo);
        var destinations = new HashSet<string>(RepoPath.PathComparer);
        foreach (var (relative, text) in files)
        {
            var path = guard.Resolve(relative, out _) ?? throw new ArgumentException("Unsafe frozen repository path.");
            if (!destinations.Add(path)) throw new ArgumentException("Aliased frozen repository paths.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text, new UTF8Encoding(false));
        }
    }

    internal static ChatResponse[] ReviewScript(ReferenceEntry[] references)
    {
        var turns = new List<ChatResponse> { ScriptedChatClient.FunctionCalls(("GetRulebook", new Dictionary<string, object?>())) };
        foreach (var entry in references.Where(r => r.Expect == "mustFind" || r.Emit))
        {
            var f = entry.Finding;
            turns.Add(ScriptedChatClient.FunctionCalls(("RecordFinding", new Dictionary<string, object?>
            {
                ["ruleId"] = f.RuleId, ["title"] = f.Title ?? "Frozen scripted finding", ["severity"] = f.Severity ?? "high",
                ["category"] = f.Category ?? "bug", ["description"] = f.Description, ["snippet"] = f.Snippet,
                ["filePath"] = f.Path, ["startLine"] = f.StartLine, ["endLine"] = f.EndLine,
            })));
        }
        turns.Add(ScriptedChatClient.FunctionCalls(("TaskDone", new Dictionary<string, object?> { ["reviewSummary"] = "Scripted plumbing run; not an accuracy measurement." })));
        return turns.ToArray();
    }

    // Stage hooks script responses from actual validated candidates, not a second validation/scoring implementation.
    private sealed class ScriptProgress(ScriptedChatClient client, ReviewContext ctx, ReferenceEntry[] references) : IRunProgress
    {
        private readonly Dictionary<string, FindingInput> _Findings = references.Where(r => r.Expect == "mustFind" || r.Emit)
            .GroupBy(r => DedupeKey.Compute(r.Finding.RuleId, r.Finding.Path, r.Finding.Snippet), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Finding, StringComparer.Ordinal);
        public void DefinitionLoaded(IReadOnlyList<StageId> stages) { }
        public void ContextFetched(string headSha) { }
        public void StageStarting(StageId stage)
        {
            if (stage == StageId.VerifyFindings && ctx.Validation.AcceptedFindings.Any(f =>
                f.DedupeKey is { } key && _Findings.TryGetValue(key, out var reference) && reference.Verification == "failed"))
            {
                client.Reset(ScriptedChatClient.Text("malformed scripted verifier"), ScriptedChatClient.Text("malformed scripted verifier"));
                return;
            }
            if (stage == StageId.VerifyFindings)
                client.Reset(ScriptedChatClient.Text(JsonSerializer.Serialize(ctx.Validation.AcceptedFindings.Select(f =>
                {
                    _Findings.TryGetValue(f.DedupeKey!, out var reference);
                    return new { key = f.DedupeKey, verdict = reference?.Verification switch
                    {
                        "rejected" => "rejected", "unverified" => "insufficient-context", _ => "confirmed",
                    }, reason = "Frozen scripted verdict.", likelihood = reference?.Likelihood ?? "plausible" };
                }), Json)));
            if (stage == StageId.CompareFindings)
            {
                var eligible = ctx.Fetch.Threads.FirstOrDefault(t => (t.IsDecision || t.Status is ReviewThreadStatus.Active or ReviewThreadStatus.Pending)
                    && t.Comments.Any(c => !string.IsNullOrWhiteSpace(c.Text)));
                client.Reset(eligible is null ? [] : ctx.Validation.AcceptedFindings.Select(f =>
                {
                    var duplicate = _Findings.TryGetValue(f.DedupeKey!, out var reference) && reference.Duplicate;
                    return ScriptedChatClient.Text(JsonSerializer.Serialize(new { key = f.DedupeKey,
                        status = duplicate ? "Duplicate" : "NoMatch", threadIds = duplicate ? new[] { eligible.Id } : [],
                        reason = "Frozen scripted comparison." }, Json));
                }).ToArray());
            }
        }
    }

    private static FindingOutput[] Project(ReviewContext ctx)
    {
        // Verifier rejection must not undo the anchor corrections applied to recorded candidates.
        var candidates = ctx.Reasoning.Collector.Findings.Where(f => f.DedupeKey is not null)
            .ToDictionary(f => f.DedupeKey!, StringComparer.Ordinal);
        return ctx.SnapshotFindingObservations().Where(o => !o.PreviouslyKnown).Select(o =>
        {
            var finding = o.DedupeKey is { } key && candidates.TryGetValue(key, out var recorded) ? recorded
                : JsonSerializer.Deserialize<RichFinding>(o.FindingJson, Json)!;
            if (finding.Anchor is not { StartLine: > 0 } anchor || anchor.EndLine < anchor.StartLine)
                throw new InvalidOperationException("Recorded observation lacks a usable finding identity.");
            return new FindingOutput(o.Id.ToString("N"), Safe(finding.RuleId), Safe(anchor.FilePath), anchor.StartLine,
                anchor.EndLine, Safe(finding.Description), o.Validation == FindingValidationStatus.NotRun ? "not-run"
                    : o.Validation.ToString().ToLowerInvariant(), o.Verification.ToString().ToLowerInvariant(),
                o.Likelihood.ToString().ToLowerInvariant(), finding.IsDuplicate || o.Comparison?.Status == FindingComparisonStatus.Duplicate,
                finding.AnchorDowngraded);
        }).ToArray();
    }

    private static string Safe(string value)
    {
        value = PromptText.Clean(value.Length > 8000 ? value[..8000] : value);
        return Regex.Replace(value,
            @"(?i)(?:authorization[""']?\s*[:=]\s*[^\r\n]+|(?:bearer|basic)\s+\S+|(?:api[_-]?key|token|password|secret|pat)[""']?\s*[:=]\s*[^\s,;]+|https?://[^\s]+|sk-[a-zA-Z0-9_-]+|-----BEGIN[\s\S]*)",
            "[redacted]", RegexOptions.None, TimeSpan.FromSeconds(1));
    }

    private static string VerificationTemplateHash()
    {
        var assembly = typeof(FindingsVerifierPrompt).Assembly;
        var templates = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith("ReviewForge.Core.Templates.Prompts.verify-findings-", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(name =>
            {
                using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
                return new { Name = name, Source = reader.ReadToEnd() };
            }).ToArray();
        return Hash(FindingsVerifierPrompt.System + JsonSerializer.Serialize(templates, Json));
    }

    private static string SettingsHash(ReviewOptions review, VerifyFindingsOptions verification)
    {
        // Hash actual generated tool contracts, never prompt/rule bytes or override paths.
        var repo = new RepoReadTools(Path.GetTempPath());
        var recording = new ReviewTools(new ReviewCollector(), new ContextStore());
        AIFunction[] functions =
        [
            AIFunctionFactory.Create(repo.ReadFile), AIFunctionFactory.Create(repo.List), AIFunctionFactory.Create(repo.Grep),
            AIFunctionFactory.Create(repo.FileDiff, "repo_file_diff"), AIFunctionFactory.Create(repo.FindReferences),
            AIFunctionFactory.Create(recording.ReadContext), AIFunctionFactory.Create(recording.GetRulebook),
            AIFunctionFactory.Create(recording.RecordFinding), AIFunctionFactory.Create(recording.RecordUncertainty),
            AIFunctionFactory.Create(recording.TaskDone),
        ];
        var tools = functions.Select(f => new { f.Name, f.Description, f.JsonSchema, f.ReturnJsonSchema });
        return Hash(JsonSerializer.Serialize(new
        {
            contract = "frozen-draft-v1", coreVersion = typeof(NativeReviewAgent).Assembly.GetName().Version?.ToString(),
            chatVersion = typeof(IChatClient).Assembly.GetName().Version?.ToString(), tools,
            review.MaxContextTokens, review.MaxIterations, review.MaxDiffChars, review.MaxDiffCharsPerFile,
            review.MaxDiffBytes, review.MaxDiffBytesPerFile, review.DiffExcludeGlobs, review.TrivialDiffSkipEnabled,
            review.GrepMaxMs, review.GrepMaxLines, readMaxLines = RepoReadTools.DefaultMaxLines,
            contextReadChars = ContextStore.MaxReadChars, verification,
            comparison = new { maxCandidates = 100, maxPromptChars = 64000, maxResponseChars = 16000, timeoutSeconds = 120,
                responseContract = "key:string,status:NoMatch|Uncertain|Duplicate,threadIds:integer[],reason:string;required;no-extra-properties" },
            timeoutSeconds = TimeoutSeconds,
        }, Json));
    }

    private static bool IsTimeout(Exception error)
        => error is OperationCanceledException or TimeoutException || error.InnerException is { } inner && IsTimeout(inner);

    private static void RequireNoExternalWrites(FakePullRequestSource source, FakeGitOps git)
    {
        if (source.PostedFindings.Count + source.PostedFindingBodies.Count + source.GeneralComments.Count
            + source.GeneralCommentDedupeKeys.Count + source.Replies.Count + source.StatusChanges.Count + source.Votes.Count
            + git.Commits.Count + git.PushAttempts.Count + git.Pushes.Count + git.RecoveryBranches.Count != 0)
            throw new InvalidOperationException("Frozen draft benchmark attempted an external write.");
    }

    private static JsonSerializerOptions CreateJson()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        options.Converters.Add(new ThreadCommentConverter());
        return options;
    }

    // ThreadComment has two public constructors, so explicitly preserve numeric-origin frozen web JSON.
    private sealed class ThreadCommentConverter : JsonConverter<ThreadComment>
    {
        public override ThreadComment Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var c = document.RootElement;
            return new(c.GetProperty("authorId").GetString()!, c.GetProperty("authorName").GetString()!,
                (ThreadCommentOrigin)c.GetProperty("origin").GetInt32(), c.GetProperty("text").GetString()!,
                c.GetProperty("publishedAt").GetDateTimeOffset());
        }
        public override void Write(Utf8JsonWriter writer, ThreadComment value, JsonSerializerOptions options)
            => JsonSerializer.Serialize(writer, new { value.AuthorId, value.AuthorName, value.Origin, value.Text, value.PublishedAt }, options);
    }
}

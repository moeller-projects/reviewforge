using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Agents.AI.Compaction;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using ReviewForge.Core.Analysis;
using ReviewForge.Core.Domain;
using ReviewForge.Core.Editing;
using ReviewForge.Core.Pipeline;
using ReviewForge.Core.Ports;
using ReviewForge.Core.Reasoning.Rules;
using ReviewForge.Core.Resolve.Domain;
using ReviewForge.Core.Telemetry;
using ReviewForge.Core.Templates;
using ReviewForge.Core.Transcripts;

namespace ReviewForge.Core.Reasoning;

/// <summary>Tuning knobs for the agent loop.</summary>
public sealed record AgentOptions
{
    public int MaxContextTokens { get; init; } = 150_000;
    public int MaxIterations { get; init; } = 30;
    public int ReadMaxLines { get; init; } = RepoReadTools.DefaultMaxLines;
    public string? PromptOverridePath { get; init; }
    public string? RuleSetsPath { get; init; }
    public IEnumerable<string>? DenyPatterns { get; init; }

    /// <summary>Directory names Grep never descends into; null = defaults (bin, obj, node_modules, .git, .vs, packages).</summary>
    public IEnumerable<string>? GrepExcludeDirs { get; init; }

    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call (P2-28).</summary>
    public int GrepMaxMs { get; init; } = RepoReadTools.DefaultGrepMaxMs;

    /// <summary>Aggregate line budget for one Grep tool call (P2-28).</summary>
    public int GrepMaxLines { get; init; } = RepoReadTools.DefaultGrepMaxLines;

    public ReasoningEffort? Effort { get; init; }
    public bool DebugLogging { get; init; }
}

/// <summary>Available tool and prompt contracts for an agent run.</summary>
public enum ToolProfile
{
    Review,
    Triage,
    Fix,
    Verification,
}

/// <summary>All inputs required to execute one native agent pass.</summary>
public sealed record AgentRunRequest(
    string UserPrompt,
    ReviewCollector Collector,
    ContextStore ContextStore,
    string RepoDir,
    ToolProfile Profile,
    RuleBook? RuleBook = null,
    IReadOnlySet<string>? ChangedFiles = null,
    DiffIndex? Diff = null,
    string? DiffText = null,
    IReadOnlySet<string>? ResolvedKeys = null,
    IReadOnlySet<long>? AllowedThreadIds = null,
    IReadOnlySet<string>? WritablePaths = null,
    int? MaxIterationsOverride = null,
    ChatTier Tier = ChatTier.Full,
    AgentTranscriptCapture? Capture = null,
    Action<TokenUsageDiagnostic>? UsageRecorded = null,
    VerifyFindingsOptions? VerificationOptions = null);

/// <summary>Explicit per-pass ownership; never ambient or attached to a cached provider client.</summary>
public sealed record AgentTranscriptCapture(
    RunTranscriptCollector Collector,
    string Stage,
    string Pass);

/// <summary>Builds and runs the native review agent with profile-specific tools.</summary>
public sealed class NativeReviewAgent(
    IChatClientFactory chatClientFactory,
    AgentOptions? options = null,
    ILogger<NativeReviewAgent>? logger = null)
{
    private readonly ILogger<NativeReviewAgent>? _Logger = logger;
    private readonly AgentOptions _Options = options ?? new AgentOptions();

    public RuleBook ComposeRuleBook(IReadOnlyList<string> changedFiles, IReadOnlyList<string> repoRootFiles)
        => new RuleBookComposer().Compose(changedFiles, repoRootFiles, _Options.RuleSetsPath);

    public AIAgent CreateAgent(AgentRunRequest request)
    {
        Validate(request);
        return BuildAgent(request, new TokenUsage(request.UsageRecorded), out _);
    }

    private ChatClientAgent BuildAgent(AgentRunRequest request, TokenUsage usage, out HashLineEditor? editor)
    {
        editor = null;
        var tools = new List<AITool>();
        // The agent SDK can dispatch streaming tools outside the client iterator's execution context.
        // An immutable pass identity joins those dispatches without any shared current-run state.
        var instructions = request.Profile switch
        {
            ToolProfile.Review => SystemPromptComposer.Compose(_Options.PromptOverridePath, request.RuleBook),
            ToolProfile.Triage => SystemPromptComposer.ComposeTriage(),
            ToolProfile.Fix => SystemPromptComposer.ComposeFixPass(),
            ToolProfile.Verification => FindingsVerifierPrompt.System,
            _ => throw new ArgumentOutOfRangeException(nameof(request.Profile)),
        };
        var effectiveTier = EffectiveTier(request);
        var maxIterations = request.VerificationOptions?.MaxIterations ?? request.MaxIterationsOverride ?? _Options.MaxIterations;

        if (request.Profile == ToolProfile.Fix)
        {
            editor = new HashLineEditor(new RepoPathGuard(request.RepoDir), request.WritablePaths!);
            tools.Add(AIFunctionFactory.Create(editor.ReadFileWithHashes));
            tools.Add(AIFunctionFactory.Create(editor.EditFile));
            var fixTools = new ReviewTools(request.Collector, request.ContextStore);
            tools.Add(AIFunctionFactory.Create(fixTools.TaskDone));
        }
        else
        {
            var repoTools = new RepoReadTools(
                request.RepoDir, _Options.DenyPatterns, _Options.ReadMaxLines, _Options.GrepExcludeDirs,
                grepMaxMs: _Options.GrepMaxMs, grepMaxLines: _Options.GrepMaxLines,
                diffText: request.DiffText, changedFiles: request.ChangedFiles, diff: request.Diff);
            tools.Add(AIFunctionFactory.Create(repoTools.ReadFile));
            tools.Add(AIFunctionFactory.Create(repoTools.List));
            tools.Add(AIFunctionFactory.Create(repoTools.Grep));
            tools.Add(AIFunctionFactory.Create(repoTools.FileDiff, "repo_file_diff"));
            tools.Add(AIFunctionFactory.Create(repoTools.FindReferences));
            var reviewTools = new ReviewTools(request.Collector, request.ContextStore,
                request.Profile == ToolProfile.Review ? request.RuleBook : null,
                request.ChangedFiles, request.Diff, resolvedKeys: request.ResolvedKeys);
            tools.Add(AIFunctionFactory.Create(reviewTools.ReadContext));
            if (request.Profile == ToolProfile.Review)
            {
                tools.Add(AIFunctionFactory.Create(reviewTools.GetRulebook));
                tools.Add(AIFunctionFactory.Create(reviewTools.RecordFinding));
                tools.Add(AIFunctionFactory.Create(reviewTools.RecordUncertainty));
                tools.Add(AIFunctionFactory.Create(reviewTools.TaskDone));
            }
            else if (request.Profile == ToolProfile.Triage)
            {
                var triageTools = new TriageTools(request.Collector, request.AllowedThreadIds!);
                tools.Add(AIFunctionFactory.Create(triageTools.RecordVerdict));
                tools.Add(AIFunctionFactory.Create(triageTools.TaskDone));
            }
        }

        var tracked = CreatePipeline(request, usage, effectiveTier, maxIterations);
        var chatOptions = chatClientFactory.CreateChatOptions(effectiveTier, _Options.Effort);
        chatOptions.Instructions = instructions;
        chatOptions.Tools = tools;
        return tracked.AsAIAgent(new ChatClientAgentOptions
        {
            Name = request.Profile switch
            {
                ToolProfile.Review => "reviewforge-native",
                ToolProfile.Triage => "reviewforge-triage",
                ToolProfile.Fix => "reviewforge-fix",
                ToolProfile.Verification => "reviewforge-verifier",
                _ => "reviewforge-native",
            },
            ChatOptions = chatOptions,
            UseProvidedChatClientAsIs = true,
            RequirePerServiceCallChatHistoryPersistence = true,
            ThrowOnChatHistoryProviderConflict = true,
            ChatHistoryProvider = new InMemoryChatHistoryProvider(),
        });
    }

    private IChatClient CreatePipeline(AgentRunRequest request, TokenUsage usage, ChatTier tier, int maxIterations)
    {
        IChatClient observed = new UsageObservationChatClient(chatClientFactory.Create(tier), usage);
        IChatClient guarded = new TaskDoneGuardChatClient(request.Collector, observed);
        IChatClient retrying = new RetryingChatClient(guarded, chatClientFactory.IsTransientFailure, _Logger);
        IChatClient invoking = new ChatClientBuilder(retrying)
            .UseFunctionInvocation(configure: c => c.MaximumIterationsPerRequest = maxIterations)
            .UsePerServiceCallChatHistoryPersistence()
            // UseProvidedChatClientAsIs disables automatic context decorators. Compact
            // each loaded request inside history persistence, not the archival history.
            .UseAIContextProviders(new CompactionProvider(new SlidingWindowCompactionStrategy(
                CompactionTriggers.TokensExceed(request.VerificationOptions?.MaxTokens ?? _Options.MaxContextTokens))))
            .Build();
        return new UsageTrackingChatClient(invoking, usage, _Logger, _Options.DebugLogging);
    }

    public async Task<ReviewResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).Result;
    }

    private async Task<AgentRunOutcome> RunCoreAsync(AgentRunRequest request, CancellationToken ct)
    {
        Validate(request);
        var usage = new TokenUsage(request.UsageRecorded);
        var startedAt = DateTimeOffset.UtcNow;
        ChatClientAgent? agent = null;
        HashLineEditor? editor = null;
        AgentSession? session = null;
        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? verificationVerdicts = null;
        var incomplete = true;
        Exception? executionFailure = null;
        try
        {
            agent = BuildAgent(request, usage, out editor);
            session = await agent.CreateSessionAsync(cancellationToken: ct).ConfigureAwait(false);
            var response = await agent.RunAsync(request.UserPrompt, session, cancellationToken: ct).ConfigureAwait(false);
            if (request.Profile == ToolProfile.Verification)
            {
                verificationVerdicts = ParseVerificationResponse(response.Messages);
                if (verificationVerdicts is null)
                {
                    response = await agent.RunAsync(ScribanTextTemplateRenderer.Default.Render("Prompts/verify-findings-retry"),
                        session, cancellationToken: ct).ConfigureAwait(false);
                    verificationVerdicts = ParseVerificationResponse(response.Messages)
                                           ?? throw new FormatException("verifier returned malformed output twice");
                }
            }

            incomplete = request.Profile != ToolProfile.Verification && !request.Collector.Done;
        }
        catch (Exception ex)
        {
            executionFailure = ex;
            throw;
        }
        finally
        {
            // Only framework-observed history: compaction and failed in-flight calls can omit content.
            if (request.Capture is {Collector.Enabled: true} capture)
            {
                try
                {
                    capture.Collector.Retain(capture.Stage, request.Profile.ToString(), capture.Pass,
                        startedAt, DateTimeOffset.UtcNow, incomplete,
                        session is null ? [] : ((InMemoryChatHistoryProvider) agent!.ChatHistoryProvider!).GetMessages(session), usage.Diagnostic);
                }
                catch
                {
                    // Keep the original agent failure/cancellation. The worker checks this
                    // flag and reports failed capture through its bounded failure journal;
                    // successful execution must still fail immediately on capture failure.
                    capture.Collector.MarkCaptureFailed();
                    if (executionFailure is null) throw;
                }
            }
        }

        EmitTelemetry(request, usage);
        var result = request.Collector.ToResult(
            request.Profile == ToolProfile.Verification ? "read-only verification agent"
            : request.Collector.Done ? "agentic tool loop" : "iteration cap reached — task_done missing",
            request.RuleBook?.VersionHash);
        return new AgentRunOutcome(result, editor, request.Collector.ThreadVerdicts,
            usage.InputTokens, usage.OutputTokens, verificationVerdicts);
    }

    private static IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? ParseVerificationResponse(IEnumerable<ChatMessage> messages)
    {
        var last = messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
        return last is null || last.Contents.OfType<FunctionCallContent>().Any() ? null : VerdictParser.Parse(last.Text);
    }

    private void EmitTelemetry(AgentRunRequest request, TokenUsage usage)
    {
        var tier = EffectiveTier(request);
        var modelTag = new TagList
        {
            {"model", chatClientFactory.ModelName(tier)},
            {"tier", tier.ToString().ToLowerInvariant()},
        };
        _Logger?.LogInformation("{Profile} agent token usage: input={InputTokens}, output={OutputTokens}, total={TotalTokens}",
            request.Profile, usage.InputTokens, usage.OutputTokens, usage.TotalTokens);
        LlmTelemetry.AgentIterations.Record(usage.Turns, modelTag);
        if (request.Profile != ToolProfile.Verification && !request.Collector.Done)
            LlmTelemetry.AgentTaskDoneMissing.Add(1, modelTag);
    }

    private static ChatTier EffectiveTier(AgentRunRequest request)
        => request.Profile switch
        {
            ToolProfile.Review => request.Tier,
            ToolProfile.Triage => ChatTier.Full,
            ToolProfile.Fix => ChatTier.Fast,
            ToolProfile.Verification => ChatTier.Fast,
            _ => throw new ArgumentOutOfRangeException(nameof(request.Profile)),
        };

    public async Task<IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>> RunVerificationAsync(
        string userPrompt, ContextStore contextStore, string repoDir, VerifyFindingsOptions limits,
        IReadOnlySet<string>? changedFiles, DiffIndex? diff, string? diffText, CancellationToken ct,
        AgentTranscriptCapture? capture = null, Action<TokenUsageDiagnostic>? usageRecorded = null)
    {
        var request = new AgentRunRequest(userPrompt, new ReviewCollector(), contextStore, repoDir, ToolProfile.Verification,
            ChangedFiles: changedFiles, Diff: diff, DiffText: diffText, Capture: capture, UsageRecorded: usageRecorded,
            VerificationOptions: limits);
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).VerificationVerdicts!;
    }

    public async Task<IReadOnlyList<ThreadVerdict>> RunTriageAsync(
        string userPrompt, ReviewCollector collector, ContextStore contextStore, string repoDir,
        IReadOnlySet<string>? changedFiles, DiffIndex? diff, string? diffText,
        IReadOnlySet<long>? allowedThreadIds, CancellationToken ct, AgentTranscriptCapture? capture = null,
        Action<TokenUsageDiagnostic>? usageRecorded = null)
    {
        var request = new AgentRunRequest(userPrompt, collector, contextStore, repoDir, ToolProfile.Triage,
            ChangedFiles: changedFiles, Diff: diff, DiffText: diffText, AllowedThreadIds: allowedThreadIds, Capture: capture, UsageRecorded: usageRecorded);
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).Verdicts;
    }

    public async Task<FixPassResult> RunWithEditToolsAsync(
        string userPrompt, ReviewCollector collector, ContextStore contextStore, string repoDir,
        IReadOnlySet<string> writablePaths, int maxIterations, CancellationToken ct, AgentTranscriptCapture? capture = null,
        Action<TokenUsageDiagnostic>? usageRecorded = null)
    {
        var request = new AgentRunRequest(userPrompt, collector, contextStore, repoDir, ToolProfile.Fix,
            WritablePaths: writablePaths, MaxIterationsOverride: maxIterations, Capture: capture, UsageRecorded: usageRecorded);
        var outcome = await RunCoreAsync(request, ct).ConfigureAwait(false);
        return new FixPassResult(outcome.Result, outcome.Editor!,
            outcome.UsageInputTokens, outcome.UsageOutputTokens);
    }

    private static void Validate(AgentRunRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.UserPrompt)) throw new ArgumentException("UserPrompt is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.RepoDir)) throw new ArgumentException("RepoDir is required.", nameof(request));
        if (request.Profile != ToolProfile.Verification && request.VerificationOptions is not null)
            throw new ArgumentException("Only the verification profile can specify verification limits.", nameof(request));
        switch (request.Profile)
        {
            case ToolProfile.Verification when request.VerificationOptions is null
                                               || request.VerificationOptions.MaxIterations < 1 || request.VerificationOptions.MaxToolCalls < 1
                                               || request.VerificationOptions.MaxTokens < 1:
                throw new ArgumentException("Verification profile requires positive request, tool and token limits.", nameof(request));
            case ToolProfile.Verification when request.AllowedThreadIds is not null || request.WritablePaths is not null
                                                                                    || request.MaxIterationsOverride is not null || request.RuleBook is not null || request.ResolvedKeys is not null:
                throw new ArgumentException("Verification profile cannot specify review, triage or fix-only fields.", nameof(request));
            case ToolProfile.Review when request.AllowedThreadIds is not null
                                         || request.WritablePaths is not null || request.MaxIterationsOverride is not null:
                throw new ArgumentException("Review profile cannot specify triage or fix-only fields.", nameof(request));
            case ToolProfile.Triage when request.AllowedThreadIds is null:
                throw new ArgumentException("Triage profile requires AllowedThreadIds.", nameof(request));
            case ToolProfile.Triage when request.WritablePaths is not null || request.MaxIterationsOverride is not null:
                throw new ArgumentException("Triage profile cannot specify fix-only fields.", nameof(request));
            case ToolProfile.Fix when request.WritablePaths is null:
                throw new ArgumentException("Fix profile requires WritablePaths.", nameof(request));
            case ToolProfile.Fix when request.AllowedThreadIds is not null:
                throw new ArgumentException("Fix profile cannot specify AllowedThreadIds.", nameof(request));
        }
    }

    private sealed record AgentRunOutcome(
        ReviewResult Result,
        HashLineEditor? Editor,
        IReadOnlyList<ThreadVerdict> Verdicts,
        long UsageInputTokens,
        long UsageOutputTokens,
        IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? VerificationVerdicts);

    private sealed class TokenUsage(Action<TokenUsageDiagnostic>? recorded = null)
    {
        public long InputTokens { get; private set; }
        public long OutputTokens { get; private set; }
        public long TotalTokens { get; private set; }
        public int Turns { get; private set; }
        public TokenUsageDiagnostic? Diagnostic { get; private set; }

        public void Observe(UsageDetails? details)
        {
            var observation = TokenUsageDiagnostic.From(details);
            Diagnostic = Diagnostic is null ? observation : Diagnostic.Add(observation);
            recorded?.Invoke(observation);
        }

        public void Add(UsageDetails? details)
        {
            Turns++;
            if (details is null) return;
            InputTokens += details.InputTokenCount ?? 0;
            OutputTokens += details.OutputTokenCount ?? 0;
            TotalTokens += details.TotalTokenCount ?? 0;
        }
    }

    // Observe real provider responses before tool-loop aggregation or synthetic task-done replies.
    private sealed class UsageObservationChatClient(IChatClient inner, TokenUsage usage) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var response = await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            usage.Observe(response.Usage);
            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var reported = false;
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken).ConfigureAwait(false))
            {
                foreach (var content in update.Contents.OfType<UsageContent>())
                {
                    reported = true;
                    usage.Observe(content.Details);
                }

                yield return update;
            }

            if (!reported) usage.Observe(null);
        }
    }

    private sealed class UsageTrackingChatClient(
        IChatClient inner,
        TokenUsage usage,
        ILogger? logger = null,
        bool debugArgs = false) : DelegatingChatClient(inner)
    {
        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var sw = Stopwatch.StartNew();
            var response = await base.GetResponseAsync(messages, options, cancellationToken);
            usage.Add(response.Usage);
            var model = options?.ModelId ?? "default";
            LlmTelemetry.LlmRequests.Add(1, new TagList {{"model", model}});
            var inputTokens = response.Usage?.InputTokenCount ?? 0;
            var outputTokens = response.Usage?.OutputTokenCount ?? 0;
            if (inputTokens > 0)
            {
                LlmTelemetry.LlmTokens.Add(inputTokens, new TagList {{"token_type", "input"}, {"model", model}});
            }

            if (outputTokens > 0)
            {
                LlmTelemetry.LlmTokens.Add(outputTokens, new TagList {{"token_type", "output"}, {"model", model}});
            }

            // Prompt-cache measurement: emitted only when the provider reports cached
            // input tokens — absence means "unsupported/unknown", never zero-spam.
            var cachedTokens = response.Usage?.CachedInputTokenCount ?? 0;
            if (cachedTokens > 0)
            {
                LlmTelemetry.LlmCachedTokens.Add(cachedTokens, new TagList {{"model", model}});
            }

            logger?.LogDebug(
                "llm call: iteration tokens in={InputTokens} out={OutputTokens} elapsed={ElapsedMs}ms toolCalls={ToolCallCount}",
                response.Usage?.InputTokenCount ?? 0, response.Usage?.OutputTokenCount ?? 0,
                sw.ElapsedMilliseconds, response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().Count());
            if (debugArgs)
            {
                foreach (var call in response.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>())
                {
                    logger?.LogDebug("tool call {Tool} argsLength={ArgsLength}", call.Name,
                        call.Arguments is null ? 0 : JsonSerializer.Serialize(call.Arguments).Length);
                }
            }

            return response;
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var update in base.GetStreamingResponseAsync(messages, options, cancellationToken))
            {
                // Usage arrives as a UsageContent on the terminal streaming update; the
                // Codex provider is always streaming under the hood, so skipping this
                // would silently under-count tokens versus the GetResponseAsync path.
                foreach (var usageContent in update.Contents.OfType<UsageContent>())
                {
                    usage.Add(usageContent.Details);
                    var cachedTokens = usageContent.Details.CachedInputTokenCount ?? 0;
                    if (cachedTokens > 0)
                    {
                        LlmTelemetry.LlmCachedTokens.Add(
                            cachedTokens,
                            new TagList {{"model", options?.ModelId ?? "default"}});
                    }
                }

                yield return update;
            }
        }
    }
}
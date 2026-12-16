using System.Diagnostics;
using Microsoft.Agents.AI;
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

namespace ReviewForge.Core.Reasoning;

/// <summary>Tuning knobs for the agent loop.</summary>
public sealed record AgentOptions
{
    public int CompactionTokenThreshold { get; init; } = 150_000;
    public int MaxToolRounds { get; init; } = 30;
    public int ReadMaxLines { get; init; } = RepoReadTools.DefaultMaxLines;
    public string? PromptOverridePath { get; init; }
    public string? RuleSetsPath { get; init; }
    public IEnumerable<string>? DenyPatterns { get; init; }

    /// <summary>Directory names Grep never descends into; null = defaults (bin, obj, node_modules, .git, .vs, packages).</summary>
    public IEnumerable<string>? GrepExcludeDirs { get; init; }

    /// <summary>Aggregate wall-clock budget (ms) for one Grep tool call.</summary>
    public int GrepMaxMs { get; init; } = RepoReadTools.DefaultGrepMaxMs;

    /// <summary>Aggregate line budget for one Grep tool call.</summary>
    public int GrepMaxLines { get; init; } = RepoReadTools.DefaultGrepMaxLines;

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
    int? MaxToolRoundsOverride = null,
    ChatTier Tier = ChatTier.Full,
    Action<TokenUsageDiagnostic>? UsageRecorded = null,
    VerifyFindingsOptions? VerificationOptions = null,
    AgentTraceCorrelation? TraceCorrelation = null);

/// <summary>Builds and runs the native review agent with profile-specific tools.</summary>
public sealed class NativeReviewAgent(
    IChatClientFactory chatClientFactory,
    AgentOptions? options = null,
    ILogger<NativeReviewAgent>? logger = null,
    ExternalRepositoryTools? externalRepositories = null,
    IAgentTraceWriter? traceWriter = null)
{
    private readonly ILogger<NativeReviewAgent>? _Logger = logger;
    private readonly IAgentTraceWriter? _TraceWriter = traceWriter;
    private readonly AgentOptions _Options = options ?? new AgentOptions();

    public RuleBook ComposeRuleBook(IReadOnlyList<string> changedFiles, IReadOnlyList<string> repoRootFiles)
        => new RuleBookComposer().Compose(changedFiles, repoRootFiles, _Options.RuleSetsPath);

    public AIAgent CreateAgent(AgentRunRequest request)
    {
        Validate(request);
        return BuildAgent(request, new AgentTokenUsage(request.UsageRecorded), out _);
    }

    private ChatClientAgent BuildAgent(AgentRunRequest request, AgentTokenUsage usage, out HashLineEditor? editor)
    {
        var toolSet = NativeAgentToolSet.Create(request, _Options, externalRepositories);
        editor = toolSet.Editor;
        var effectiveTier = EffectiveTier(request);
        var maxToolRounds = request.VerificationOptions?.MaxToolRounds ?? request.MaxToolRoundsOverride ?? _Options.MaxToolRounds;
        var tracked = NativeAgentPipeline.Create(chatClientFactory, _Options, request.Collector,
            usage, effectiveTier, maxToolRounds, _Logger);
        var chatOptions = chatClientFactory.CreateChatOptions(effectiveTier);
        chatOptions.Instructions = toolSet.Instructions;
        chatOptions.Tools = toolSet.Tools;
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

    public async Task<ReviewResult> RunAsync(AgentRunRequest request, CancellationToken ct)
    {
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).Result;
    }

    private async Task<AgentRunOutcome> RunCoreAsync(AgentRunRequest request, CancellationToken ct)
    {
        Validate(request);
        var usage = new AgentTokenUsage(request.UsageRecorded);
        var agent = BuildAgent(request, usage, out var editor);
        var session = await agent.CreateSessionAsync(cancellationToken: ct).ConfigureAwait(false);
        var capture = _TraceWriter is not null && request.TraceCorrelation is not null;
        var startedAt = capture ? DateTimeOffset.UtcNow : default;
        var passId = capture ? Guid.NewGuid() : default;
        var outcome = AgentTraceOutcome.Failed;
        try
        {
            var response = await agent.RunAsync(request.UserPrompt, session, cancellationToken: ct).ConfigureAwait(false);
            IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? verificationVerdicts = null;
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

            EmitTelemetry(request, usage);
            var result = request.Collector.ToResult(
                request.Profile == ToolProfile.Verification ? "read-only verification agent"
                : request.Collector.Done ? "agentic tool loop" : "tool-round cap reached — task_done missing",
                request.RuleBook?.VersionHash);
            outcome = AgentTraceOutcome.Returned;
            return new AgentRunOutcome(result, editor, request.Collector.ThreadVerdicts,
                usage.InputTokens, usage.OutputTokens, verificationVerdicts);
        }
        catch (OperationCanceledException)
        {
            outcome = AgentTraceOutcome.Cancelled;
            throw;
        }
        finally
        {
            if (capture)
                await ExportTraceAsync(agent, session, request, passId, startedAt, DateTimeOffset.UtcNow, outcome).ConfigureAwait(false);
        }
    }

    private async Task ExportTraceAsync(ChatClientAgent agent, AgentSession session, AgentRunRequest request,
        Guid passId, DateTimeOffset startedAt, DateTimeOffset endedAt, AgentTraceOutcome outcome)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var history = ((InMemoryChatHistoryProvider)agent.ChatHistoryProvider!).GetMessages(session);
            var trace = AgentTraceProjection.Create(request.TraceCorrelation!, passId, request.Profile,
                startedAt, endedAt, outcome, history ?? [], timeout.Token);
            await _TraceWriter!.WriteAsync(trace, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Approved diagnostic exception: export must never replace execution/cancellation outcomes.
            var category = error is OperationCanceledException ? "timeout"
                : error is IOException or UnauthorizedAccessException ? "storage" : "projection-or-export";
            _Logger?.LogWarning("Agent trace export unavailable: run={RunId} pass={PassId} category={Category}",
                request.TraceCorrelation!.RunId, passId, category);
        }
    }

    private static IReadOnlyDictionary<string, FindingsVerifierPrompt.Verdict>? ParseVerificationResponse(IEnumerable<ChatMessage> messages)
    {
        var last = messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
        return last is null || last.Contents.OfType<FunctionCallContent>().Any() ? null : VerdictParser.Parse(last.Text);
    }

    private void EmitTelemetry(AgentRunRequest request, AgentTokenUsage usage)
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
        Action<TokenUsageDiagnostic>? usageRecorded = null, AgentTraceCorrelation? traceCorrelation = null)
    {
        var request = new AgentRunRequest(userPrompt, new ReviewCollector(), contextStore, repoDir, ToolProfile.Verification,
            ChangedFiles: changedFiles, Diff: diff, DiffText: diffText, UsageRecorded: usageRecorded,
            VerificationOptions: limits, TraceCorrelation: traceCorrelation);
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).VerificationVerdicts!;
    }

    public async Task<IReadOnlyList<ThreadVerdict>> RunTriageAsync(
        string userPrompt, ReviewCollector collector, ContextStore contextStore, string repoDir,
        IReadOnlySet<string>? changedFiles, DiffIndex? diff, string? diffText,
        IReadOnlySet<long>? allowedThreadIds, CancellationToken ct,
        Action<TokenUsageDiagnostic>? usageRecorded = null, AgentTraceCorrelation? traceCorrelation = null)
    {
        var request = new AgentRunRequest(userPrompt, collector, contextStore, repoDir, ToolProfile.Triage,
            ChangedFiles: changedFiles, Diff: diff, DiffText: diffText, AllowedThreadIds: allowedThreadIds, UsageRecorded: usageRecorded,
            TraceCorrelation: traceCorrelation);
        return (await RunCoreAsync(request, ct).ConfigureAwait(false)).Verdicts;
    }

    public async Task<FixPassResult> RunWithEditToolsAsync(
        string userPrompt, ReviewCollector collector, ContextStore contextStore, string repoDir,
        IReadOnlySet<string> writablePaths, int maxToolRounds, CancellationToken ct,
        Action<TokenUsageDiagnostic>? usageRecorded = null, AgentTraceCorrelation? traceCorrelation = null)
    {
        var request = new AgentRunRequest(userPrompt, collector, contextStore, repoDir, ToolProfile.Fix,
            WritablePaths: writablePaths, MaxToolRoundsOverride: maxToolRounds, UsageRecorded: usageRecorded,
            TraceCorrelation: traceCorrelation);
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
                                               || request.VerificationOptions.MaxToolRounds < 1:
                throw new ArgumentException("Verification profile requires options with a positive tool-round limit.", nameof(request));
            case ToolProfile.Verification when request.AllowedThreadIds is not null || request.WritablePaths is not null
                                                                                    || request.MaxToolRoundsOverride is not null || request.RuleBook is not null || request.ResolvedKeys is not null:
                throw new ArgumentException("Verification profile cannot specify review, triage or fix-only fields.", nameof(request));
            case ToolProfile.Review when request.AllowedThreadIds is not null
                                         || request.WritablePaths is not null || request.MaxToolRoundsOverride is not null:
                throw new ArgumentException("Review profile cannot specify triage or fix-only fields.", nameof(request));
            case ToolProfile.Triage when request.AllowedThreadIds is null:
                throw new ArgumentException("Triage profile requires AllowedThreadIds.", nameof(request));
            case ToolProfile.Triage when request.WritablePaths is not null || request.MaxToolRoundsOverride is not null:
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
}

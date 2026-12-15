using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using ReviewForge.Core.Ports;
using ReviewForge.Infrastructure.Codex;

namespace ReviewForge.Infrastructure.Chat;

/// <summary>
/// Builds the model client for the configured provider. No engine fallback — config errors throw.
/// Clients are cached per <see cref="ChatTier"/> process-wide: each run sharing this factory must
/// not open a fresh transport (socket exhaustion), and the Codex credential is read from disk
/// once per created client. When the Fast model is unset it aliases the Full transport;
/// request options still select each tier's reasoning effort independently.
/// </summary>
public sealed class ChatClientFactory : IChatClientFactory, IDisposable
{
    public const string CodexEndpoint = "https://chatgpt.com/backend-api/codex";
    private readonly ConcurrentDictionary<ChatTier, Lazy<IChatClient>> _Clients = new();
    private readonly HttpMessageHandler? _HttpHandler;

    private readonly ChatProviderOptions _Options;

    public ChatClientFactory(
        ChatProviderOptions options,
        HttpMessageHandler? httpHandler = null,
        LlmGovernor? governor = null)
    {
        _Options = options;
        _HttpHandler = httpHandler;
        _Governor = governor;
    }

    private readonly LlmGovernor? _Governor;

    public string ModelName(ChatTier tier)
        // Whitespace FollowUpModel counts as UNSET here and in Create(Fast): a blank value
        // must alias the Full tier (blank ModelId would go out on the Full client otherwise).
        => ResolveModelName(tier == ChatTier.Fast && !string.IsNullOrWhiteSpace(_Options.FollowUpModel)
            ? _Options.FollowUpModel!
            : _Options.Model);

    public ChatOptions CreateChatOptions(ChatTier tier, ReasoningEffort? reasoningEffort = null)
    {
        var effort = (tier == ChatTier.Fast ? _Options.Models.Fast.ReasoningEffort : null)
                     ?? _Options.Models.Full.ReasoningEffort
                     ?? reasoningEffort
                     ?? _Options.LegacyReasoningEffort;
        return new ChatOptions
        {
            ModelId = ModelName(tier),
            Reasoning = effort is { } value ? new ReasoningOptions { Effort = value } : null,
        };
    }

    public IChatClient Create(ChatTier tier)
    {
        if (tier == ChatTier.Fast && string.IsNullOrWhiteSpace(_Options.FollowUpModel))
        {
            return Create(ChatTier.Full); // Effort belongs to request options, not the shared transport.
        }

        return _Clients.GetOrAdd(tier, static (_, self) => new Lazy<IChatClient>(self.BuildClient, true), this).Value;
    }

    public bool IsTransientFailure(Exception exception) => exception switch
    {
        HttpRequestException {StatusCode: null} => true,
        HttpRequestException {StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests} => true,
        HttpRequestException {StatusCode: { } status} when (int) status >= 500 => true,
        TimeoutException => true,
        ClientResultException { Status: 408 or 429 or >= 500 } => true,
        _ => false,
    };

    /// <summary>Releases every created client's transport (if any) on host shutdown.</summary>
    public void Dispose()
    {
        foreach (var lazy in _Clients.Values)
        {
            if (lazy.IsValueCreated && lazy.Value is IDisposable d)
            {
                d.Dispose();
            }
        }
    }

    private IChatClient BuildClient()
    {
        IChatClient raw = _Options.Provider switch
        {
            ChatProviderKind.OpenAiCodex => CreateCodexClient(),
            ChatProviderKind.OpenAi => CreateOpenAiClient(),
            _ => throw new InvalidOperationException($"unknown reasoning provider '{_Options.Provider}'"),
        };

        // Between usage tracking and the transport: tracking measures real provider
        // traffic, the governor shapes it. Both tiers share one process-wide governor.
        return _Governor is { } governor
            ? new GovernedChatClient(raw, governor, _Options.GovernorAcquireTimeoutSeconds)
            : raw;
    }

    /// <summary>Strips the provider routing prefix, e.g. "openai-codex:gpt-5.6-luna" → "gpt-5.6-luna".</summary>
    public static string ResolveModelName(string configured)
        => configured.Split(':', 2) is [var prefix, var rest] && prefix.StartsWith("openai", StringComparison.Ordinal)
            ? rest
            : configured;

    private IChatClient CreateCodexClient()
    {
        var credential = new CodexCredential(
            _Options.CredentialPath ?? ChatProviderOptions.DefaultCredentialPath(), _HttpHandler);
        var authHandler = new CodexAuthHandler(credential)
        {
            InnerHandler = _HttpHandler ?? new HttpClientHandler(),
        };
        HttpMessageHandler transportHandler = authHandler;
        if (string.Equals(
                Environment.GetEnvironmentVariable(CodexHttpDebugHandler.EnvironmentVariable),
                "1",
                StringComparison.Ordinal))
        {
            var aspnetEnvironment = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
            var dotnetEnvironment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");
            if (string.Equals(aspnetEnvironment, "Production", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(dotnetEnvironment, "Production", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"{CodexHttpDebugHandler.EnvironmentVariable}=1 is refused in Production: " +
                    "the debug handler logs truncated request/response bodies containing source code.");
            }

            Console.Error.WriteLine(
                $"[codex-http] WARNING: wire debug logging enabled ({CodexHttpDebugHandler.EnvironmentVariable}=1); " +
                "truncated request/response bodies (may contain source code) are written to stderr.");
            transportHandler = new CodexHttpDebugHandler {InnerHandler = authHandler};
        }

        var authHttp = new HttpClient(transportHandler);

        var client = new ResponsesChatClientAdapter(
            new OpenAIClient(new ApiKeyCredential("unused"), new OpenAIClientOptions
            {
                Endpoint = new Uri(CodexEndpoint),
                RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
                Transport = new HttpClientPipelineTransport(authHttp),
            }).GetResponsesClient());

        var configured = new ChatClientBuilder(client)
            .ConfigureOptions(options => ConfigureLocalHistory(options, streaming: true))
            .Build();

        return new CodexStreamingChatClient(configured);
    }

    private IChatClient CreateOpenAiClient()
    {
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
                     ?? throw new InvalidOperationException("OPENAI_API_KEY environment variable missing");

        var clientOptions = new OpenAIClientOptions
        {
            RetryPolicy = new ClientRetryPolicy(0), // RetryingChatClient owns retries and per-session budgets.
        };
        if (_HttpHandler is not null)
            clientOptions.Transport = new HttpClientPipelineTransport(new HttpClient(_HttpHandler, disposeHandler: false));

        return new ChatClientBuilder(new ResponsesChatClientAdapter(
            new OpenAIClient(new ApiKeyCredential(apiKey), clientOptions).GetResponsesClient()))
            .ConfigureOptions(options => ConfigureLocalHistory(options, streaming: false))
            .Build();
    }

    private static void ConfigureLocalHistory(ChatOptions options, bool streaming)
    {
        if (options.ConversationId is not null)
            throw new InvalidOperationException("ReviewForge requires local Responses history.");
        var original = options.RawRepresentationFactory;
        options.RawRepresentationFactory = client =>
        {
            var raw = original?.Invoke(client) as CreateResponseOptions ?? new CreateResponseOptions();
            if (raw.PreviousResponseId is not null || raw.ConversationOptions is not null)
                throw new InvalidOperationException("ReviewForge requires local Responses history.");
            raw.StoredOutputEnabled = false;
            if (streaming) raw.StreamingEnabled = true;
            return raw;
        };
    }
}

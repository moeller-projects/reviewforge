// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ClientModel;
using System.ClientModel.Primitives;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

#pragma warning disable S3011 // Reflection should not be used to increase accessibility of classes, methods, or fields
#pragma warning disable SA1204 // Static elements should appear before instance elements
#pragma warning disable MEAI001 // OpenAIRequestPolicies is experimental

namespace ReviewForge.Infrastructure.Chat;

/// <summary>Represents an <see cref="IChatClient"/> for an <see cref="ResponsesClient"/>.</summary>
internal sealed class ResponsesChatClientAdapter : IChatClient
{
    // These delegate instances are used to call the internal overloads of CreateResponseAsync and CreateResponseStreamingAsync that accept
    // a RequestOptions. These should be replaced once a better way to pass RequestOptions is available.

    private static readonly Func<ResponsesClient, CreateResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>?
        _createResponseStreamingAsync =
        (Func<ResponsesClient, CreateResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>?)
        typeof(ResponsesClient).GetMethod(
            nameof(ResponsesClient.CreateResponseStreamingAsync), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, [typeof(CreateResponseOptions), typeof(RequestOptions)], null)
        ?.CreateDelegate(typeof(Func<ResponsesClient, CreateResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>));

    private static readonly Func<ResponsesClient, GetResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>?
        _getResponseStreamingAsync =
        (Func<ResponsesClient, GetResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>?)
        typeof(ResponsesClient).GetMethod(
            nameof(ResponsesClient.GetResponseStreamingAsync), BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null, [typeof(GetResponseOptions), typeof(RequestOptions)], null)
        ?.CreateDelegate(typeof(Func<ResponsesClient, GetResponseOptions, RequestOptions, Task<AsyncStreamingResult<StreamingResponseUpdate>>>));

    /// <summary>Metadata about the client.</summary>
    private readonly ChatClientMetadata _metadata;

    /// <summary>The underlying <see cref="ResponsesClient" />.</summary>
    private readonly ResponsesClient _responseClient;

    /// <summary>The default model ID to use for the chat client.</summary>
    private readonly string? _defaultModelId;

    /// <summary>Caller-registered policies applied to every <see cref="RequestOptions"/>.</summary>
    private readonly OpenAIRequestPolicies _requestPolicies = new();

    /// <summary>Initializes a new instance of the <see cref="ResponsesChatClientAdapter"/> class for the specified <see cref="ResponsesClient"/>.</summary>
    /// <param name="responseClient">The underlying client.</param>
    /// <param name="defaultModelId">The default model ID to use for the chat client.</param>
    /// <exception cref="ArgumentNullException"><paramref name="responseClient"/> is <see langword="null"/>.</exception>
    public ResponsesChatClientAdapter(ResponsesClient responseClient, string? defaultModelId = null)
    {
        ArgumentNullException.ThrowIfNull(responseClient);

        _responseClient = responseClient;
        _defaultModelId = defaultModelId;

        _metadata = new("openai", responseClient.Endpoint, defaultModelId);
    }

    /// <inheritdoc />
    object? IChatClient.GetService(Type serviceType, object? serviceKey)
    {
        ArgumentNullException.ThrowIfNull(serviceType);

        return
            serviceKey is not null ? null :
            serviceType == typeof(ChatClientMetadata) ? _metadata :
            serviceType == typeof(ResponsesClient) ? _responseClient :
            serviceType == typeof(OpenAIRequestPolicies) ? _requestPolicies :
            serviceType.IsInstanceOfType(this) ? this :
            null;
    }

    /// <inheritdoc />
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        OpenAIClientExtensions.AddOpenAIApiType(OpenAIClientExtensions.OpenAIApiTypeResponses);

        // Convert the inputs into what ResponsesClient expects.
        var openAIOptions = ResponsesRequestMapper.AsCreateResponseOptions(this, _defaultModelId, options, out string? openAIConversationId);

        // Provided continuation token signals that an existing background response should be fetched.
        if (GetContinuationToken(messages, options) is { } token)
        {
            var getTask = _responseClient.GetResponseAsync(token.ResponseId, include: null, stream: null, startingAfter: null, includeObfuscation: null, cancellationToken.ToRequestOptions(streaming: false, _requestPolicies));
            var response = (ResponseResult)await getTask.ConfigureAwait(false);
            return ResponsesResponseMapper.FromOpenAIResponse(response, openAIOptions, openAIConversationId);
        }

        foreach (var responseItem in ResponsesRequestMapper.ToOpenAIResponseItems(messages, options))
        {
            openAIOptions.InputItems.Add(responseItem);
        }

        // Make the call to the ResponsesClient.
        var createTask = _responseClient.CreateResponseAsync((BinaryContent)openAIOptions, cancellationToken.ToRequestOptions(streaming: false, _requestPolicies));
        var openAIResponsesResult = (ResponseResult)await createTask.ConfigureAwait(false);

        // Convert the response to a ChatResponse.
        return ResponsesResponseMapper.FromOpenAIResponse(openAIResponsesResult, openAIOptions, openAIConversationId);
    }

    /// <inheritdoc />
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);

        OpenAIClientExtensions.AddOpenAIApiType(OpenAIClientExtensions.OpenAIApiTypeResponses);

        var openAIOptions = ResponsesRequestMapper.AsCreateResponseOptions(this, _defaultModelId, options, out string? openAIConversationId);
        openAIOptions.StreamingEnabled = true;

        // Provided continuation token signals that an existing background response should be fetched.
        if (GetContinuationToken(messages, options) is { } token)
        {
            GetResponseOptions getOptions = new(token.ResponseId) { StartingAfter = token.SequenceNumber, StreamingEnabled = true };

            Debug.Assert(_getResponseStreamingAsync is not null, $"Unable to find {nameof(_getResponseStreamingAsync)} method");
            IAsyncEnumerable<StreamingResponseUpdate> getUpdates = AwaitUpdatesAsync(_getResponseStreamingAsync is not null ? _getResponseStreamingAsync(_responseClient, getOptions, cancellationToken.ToRequestOptions(streaming: true, _requestPolicies)) : _responseClient.GetResponseStreamingAsync(getOptions, cancellationToken), cancellationToken);

            return ResponsesStreamingMapper.FromOpenAIStreamingResponseUpdatesAsync(getUpdates, openAIOptions, openAIConversationId, token.ResponseId, cancellationToken);
        }

        foreach (var responseItem in ResponsesRequestMapper.ToOpenAIResponseItems(messages, options))
        {
            openAIOptions.InputItems.Add(responseItem);
        }

        Debug.Assert(_createResponseStreamingAsync is not null, $"Unable to find {nameof(_createResponseStreamingAsync)} method");
        IAsyncEnumerable<StreamingResponseUpdate> createUpdates = AwaitUpdatesAsync(
            _createResponseStreamingAsync is not null
                ? _createResponseStreamingAsync(_responseClient, openAIOptions, cancellationToken.ToRequestOptions(streaming: true, _requestPolicies))
                : _responseClient.CreateResponseStreamingAsync(openAIOptions, cancellationToken),
            cancellationToken);

        return ResponsesStreamingMapper.FromOpenAIStreamingResponseUpdatesAsync(createUpdates, openAIOptions, openAIConversationId, cancellationToken: cancellationToken);
    }

    private static async IAsyncEnumerable<StreamingResponseUpdate> AwaitUpdatesAsync(Task<AsyncStreamingResult<StreamingResponseUpdate>> task, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var result = await task.ConfigureAwait(false);
        await foreach (var update in result.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return update;
        }
    }

    /// <inheritdoc />
    void IDisposable.Dispose()
    {
        // Nothing to dispose.
    }

    private static ResponsesClientContinuationToken? GetContinuationToken(IEnumerable<ChatMessage> messages, ChatOptions? options = null)
    {
        if (options?.ContinuationToken is { } token)
        {
            if (messages.Any())
            {
                throw new InvalidOperationException("Messages are not allowed when continuing a background response using a continuation token.");
            }

            return ResponsesClientContinuationToken.FromToken(token);
        }

        return null;
    }

    /// <summary>DTO for an array element in OpenAI Responses' "Function tool call output".</summary>
    internal sealed class FunctionToolCallOutputElement
    {
        [JsonPropertyName("type")]
        public string? Type { get; set; } // input_text, input_image, or input_file

        [JsonPropertyName("text")]
        public string? Text { get; set; }

        [JsonPropertyName("image_url")]
        public string? ImageUrl { get; set; }

        [JsonPropertyName("file_id")]
        public string? FileId { get; set; }

        [JsonPropertyName("file_data")]
        public string? FileData { get; set; }

        [JsonPropertyName("file_url")]
        public string? FileUrl { get; set; }

        [JsonPropertyName("filename")]
        public string? FileName { get; set; }
    }
}

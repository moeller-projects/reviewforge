// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;
using static ReviewForge.Infrastructure.Chat.ResponsesResponseMapper;

#pragma warning disable S1226 // Method parameters may track per-stream conversation state
#pragma warning disable SCME0001 // OpenAI JsonPatch APIs are experimental
namespace ReviewForge.Infrastructure.Chat;

/// <summary>Translates an OpenAI Responses event stream while tracking per-stream response state.</summary>
internal static class ResponsesStreamingMapper
{
    internal static async IAsyncEnumerable<ChatResponseUpdate> FromOpenAIStreamingResponseUpdatesAsync(
        IAsyncEnumerable<StreamingResponseUpdate> streamingResponseUpdates,
        CreateResponseOptions? options,
        string? conversationId,
        string? resumeResponseId = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        DateTimeOffset? createdAt = null;
        string? responseId = resumeResponseId;
        string? modelId = null;
        string? lastMessageId = null;
        ChatRole? lastRole = null;
        bool anyFunctions = false;
        bool storedOutputDisabled = false;
        string? serviceTier = null;
        string? systemFingerprint = null;
        ResponseStatus? latestResponseStatus = null;
        Dictionary<string, ToolApprovalRequestContent>? mcpApprovalRequests = null;

        UpdateConversationId(resumeResponseId);

        await foreach (var streamingUpdate in streamingResponseUpdates.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            // Create an update populated with the current state of the response.
            ChatResponseUpdate CreateUpdate(AIContent? content = null) =>
                new(lastRole, content is not null ? [content] : null)
                {
                    ContinuationToken = CreateContinuationToken(
                        responseId!,
                        latestResponseStatus,
                        options?.BackgroundModeEnabled,
                        streamingUpdate.SequenceNumber),
                    ConversationId = conversationId,
                    CreatedAt = createdAt,
                    MessageId = lastMessageId,
                    ModelId = modelId,
                    RawRepresentation = streamingUpdate,
                    ResponseId = responseId,
                };

            switch (streamingUpdate)
            {
                case StreamingResponseCreatedUpdate createdUpdate:
                    createdAt = createdUpdate.Response.CreatedAt;
                    responseId = createdUpdate.Response.Id;
                    UpdateConversationId(responseId, createdUpdate.Response);
                    modelId = createdUpdate.Response.Model;
                    latestResponseStatus = createdUpdate.Response.Status;
                    goto default;

                case StreamingResponseQueuedUpdate queuedUpdate:
                    createdAt = queuedUpdate.Response.CreatedAt;
                    responseId = queuedUpdate.Response.Id;
                    UpdateConversationId(responseId, queuedUpdate.Response);
                    modelId = queuedUpdate.Response.Model;
                    latestResponseStatus = queuedUpdate.Response.Status;
                    goto default;

                case StreamingResponseInProgressUpdate inProgressUpdate:
                    createdAt = inProgressUpdate.Response.CreatedAt;
                    responseId = inProgressUpdate.Response.Id;
                    UpdateConversationId(responseId, inProgressUpdate.Response);
                    modelId = inProgressUpdate.Response.Model;
                    latestResponseStatus = inProgressUpdate.Response.Status;
                    goto default;

                case StreamingResponseIncompleteUpdate incompleteUpdate:
                    createdAt = incompleteUpdate.Response.CreatedAt;
                    responseId = incompleteUpdate.Response.Id;
                    UpdateConversationId(responseId, incompleteUpdate.Response);
                    modelId = incompleteUpdate.Response.Model;
                    latestResponseStatus = incompleteUpdate.Response.Status;
                    goto default;

                case StreamingResponseFailedUpdate failedUpdate:
                    createdAt = failedUpdate.Response.CreatedAt;
                    responseId = failedUpdate.Response.Id;
                    UpdateConversationId(responseId, failedUpdate.Response);
                    modelId = failedUpdate.Response.Model;
                    latestResponseStatus = failedUpdate.Response.Status;
                    goto default;

                case StreamingResponseCompletedUpdate completedUpdate:
                {
                    createdAt = completedUpdate.Response.CreatedAt;
                    responseId = completedUpdate.Response.Id;
                    UpdateConversationId(responseId, completedUpdate.Response);
                    modelId = completedUpdate.Response.Model;
                    latestResponseStatus = completedUpdate.Response?.Status;
                    var update = CreateUpdate(ToUsageDetails(completedUpdate.Response) is { } usage ? new UsageContent(usage) : null);
                    update.FinishReason =
                        AsFinishReason(completedUpdate.Response?.IncompleteStatusDetails?.Reason) ??
                        (anyFunctions ? ChatFinishReason.ToolCalls :
                        ChatFinishReason.Stop);
                    yield return update;
                    break;
                }

                case StreamingResponseOutputItemAddedUpdate outputItemAddedUpdate:
                    switch (outputItemAddedUpdate.Item)
                    {
                        case MessageResponseItem mri:
                            lastMessageId = outputItemAddedUpdate.Item.Id;
                            lastRole = AsChatRole(mri.Role);
                            break;

                        case FunctionCallResponseItem fcri:
                            anyFunctions = true;
                            lastRole = ChatRole.Assistant;
                            break;
                    }

                    goto default;

                case StreamingResponseOutputTextDeltaUpdate outputTextDeltaUpdate:
                    yield return CreateUpdate(new TextContent(outputTextDeltaUpdate.Delta));
                    break;

                case StreamingResponseReasoningSummaryTextDeltaUpdate reasoningSummaryTextDeltaUpdate:
                    yield return CreateUpdate(CreateReasoningContent(reasoningSummaryTextDeltaUpdate.Delta, protectedData: null, reasoningSummaryTextDeltaUpdate.ItemId));
                    break;

                case StreamingResponseReasoningTextDeltaUpdate reasoningTextDeltaUpdate:
                    yield return CreateUpdate(CreateReasoningContent(reasoningTextDeltaUpdate.Delta, protectedData: null, reasoningTextDeltaUpdate.ItemId));
                    break;

                case StreamingResponseImageGenerationCallInProgressUpdate imageGenInProgress:
                    yield return CreateUpdate(new ImageGenerationToolCallContent(imageGenInProgress.ItemId)
                    {
                        RawRepresentation = imageGenInProgress,
                    });
                    break;

                case StreamingResponseImageGenerationCallPartialImageUpdate streamingImageGenUpdate:
                    yield return CreateUpdate(GetImageGenerationResult(streamingImageGenUpdate, options));
                    break;

                case StreamingResponseCodeInterpreterCallCodeDeltaUpdate codeInterpreterDeltaUpdate:
                    yield return CreateUpdate(new CodeInterpreterToolCallContent(codeInterpreterDeltaUpdate.ItemId)
                    {
                        Inputs = [new DataContent(Encoding.UTF8.GetBytes(codeInterpreterDeltaUpdate.Delta), OpenAIClientExtensions.PythonMediaType)],
                        RawRepresentation = codeInterpreterDeltaUpdate,
                    });
                    break;

                case StreamingResponseWebSearchCallInProgressUpdate webSearchInProgressUpdate:
                    yield return CreateUpdate(new WebSearchToolCallContent(webSearchInProgressUpdate.ItemId)
                    {
                        RawRepresentation = webSearchInProgressUpdate,
                    });
                    break;

                case StreamingResponseOutputItemDoneUpdate outputItemDoneUpdate:
                    switch (outputItemDoneUpdate.Item)
                    {
                        // Translate completed ResponseItems into their corresponding abstraction representations.
                        case FunctionCallResponseItem fcri:
                            yield return CreateUpdate(OpenAIClientExtensions.ParseCallContent(fcri.FunctionArguments.ToString(), fcri.CallId, fcri.FunctionName));
                            break;

                        case McpToolCallItem mtci:
                            var mcpUpdate = CreateUpdate();
                            AddMcpToolCallContent(mtci, mcpUpdate.Contents);
                            yield return mcpUpdate;
                            break;

                        case McpToolCallApprovalRequestItem mtcari:
                            // We are reusing the mtcari.Id as the McpServerToolCallContent.CallId since we don't have one yet.
                            var streamApprovalRequest = new ToolApprovalRequestContent(mtcari.Id, new McpServerToolCallContent(mtcari.Id, mtcari.ToolName, mtcari.ServerLabel)
                            {
                                Arguments = JsonSerializer.Deserialize(mtcari.ToolArguments, OpenAIJsonContext.Default.IDictionaryStringObject),
                                RawRepresentation = mtcari,
                            })
                            {
                                RawRepresentation = mtcari,
                            };

                            // Store for correlation with responses.
                            (mcpApprovalRequests ??= new())[mtcari.Id] = streamApprovalRequest;
                            yield return CreateUpdate(streamApprovalRequest);
                            break;

                        case McpToolCallApprovalResponseItem mtcari
                            when mcpApprovalRequests?.TryGetValue(mtcari.ApprovalRequestId, out ToolApprovalRequestContent? request) is true:
                            _ = mcpApprovalRequests.Remove(mtcari.ApprovalRequestId);

                            // Correlate with the original request to reuse its ToolCall.
                            // McpToolCallApprovalResponseItem without a correlated request falls through to default.
                            yield return CreateUpdate(new ToolApprovalResponseContent(
                                mtcari.ApprovalRequestId,
                                mtcari.Approved,
                                request.ToolCall)
                            {
                                RawRepresentation = mtcari,
                            });
                            break;

                        case FunctionCallOutputResponseItem functionCallOutputItem:
                            lastRole ??= ChatRole.Assistant;
                            yield return CreateUpdate(new FunctionResultContent(functionCallOutputItem.CallId, functionCallOutputItem.FunctionOutput) { RawRepresentation = functionCallOutputItem });
                            break;

                        case CodeInterpreterCallResponseItem cicri:
                            // The CodeInterpreterToolCallContent has already been yielded as part of delta updates.
                            // Only yield the CodeInterpreterToolResultContent here for the outputs.
                            yield return CreateUpdate(CreateCodeInterpreterResultContent(cicri));
                            break;

                        case WebSearchCallResponseItem wscri:
                            // The WebSearchToolCallContent has already been yielded as part of in-progress updates.
                            // Yield a second one here with queries populated, which coalescing will merge with the first.
                            yield return CreateUpdate(new WebSearchToolCallContent(wscri.Id)
                            {
                                Queries = GetWebSearchQueries(wscri),
                            });

                            // Also yield the WebSearchToolResultContent.
                            yield return CreateUpdate(new WebSearchToolResultContent(wscri.Id)
                            {
                                Outputs = GetWebSearchSources(wscri),
                                RawRepresentation = wscri,
                            });
                            break;

                        // MessageResponseItems will have already had their content yielded as part of delta updates.
                        // However, those deltas didn't yield annotations. If there are any annotations, yield them now.
                        case MessageResponseItem mri when mri.Content is { Count: > 0 } mriContent && mriContent.Any(c => c.OutputTextAnnotations is { Count: > 0 }):
                            AIContent annotatedContent = new(); // do not include RawRepresentation to avoid duplication with already yielded deltas
                            foreach (var c in mriContent)
                            {
                                PopulateAnnotations(c, annotatedContent);
                            }
                            yield return CreateUpdate(annotatedContent);
                            break;

                        // For ReasoningResponseItem, if there's encrypted content, we need to yield that
                        // so that it can be coalesced with the streamed text deltas and roundtripped.
                        // Since we may have already yielded reasoning deltas, we explicitly avoid setting
                        // the RawRepresentation here to avoid duplication, as when roundtripping that
                        // raw representation will be preferred. The reasoning item's id is stashed in
                        // AdditionalProperties (which survives coalescing and serialization, unlike
                        // RawRepresentation) so that it can be sent back on a subsequent request; stateless
                        // (store=false) resume of encrypted reasoning is rejected by the service without it.
                        case ReasoningResponseItem rri when rri.EncryptedContent is { Length: > 0 } encryptedContent:
                            yield return CreateUpdate(CreateReasoningContent(text: null, protectedData: encryptedContent, itemId: rri.Id));
                            break;

                        // The ImageGenerationToolCallContent has already been yielded as part of in-progress updates,
                        // but any partial images yielded along the way are lower-quality intermediate renders rather than
                        // deltas of the final image. Yield the final image here; coalescing will replace the partial
                        // results with this one, since they share the same CallId. This mirrors the non-streaming path,
                        // which produces a result for every ImageGenerationCallResponseItem.
                        case ImageGenerationCallResponseItem imageGenItem:
                            yield return CreateUpdate(CreateImageGenerationResultContent(imageGenItem, options));
                            break;

                        // For ResponseItems where we've already yielded partial deltas for the whole content,
                        // we still want to yield an update, but we don't want it to include the ResponseItem
                        // as the RawRepresentation, since if it did, when roundtripping we'd end up sending
                        // the same content twice (first from the deltas, then from the raw response item).
                        // Just yield an update without AIContent for the ResponseItem.
                        case MessageResponseItem or ReasoningResponseItem or ImageGenerationCallResponseItem:
                            yield return CreateUpdate();
                            break;

                        // FileSearch items contain both the call and results inline, so we emit a call+result pair.
                        // ComputerCall results arrive as a separate ComputerCallOutputResponseItem.
                        case FileSearchCallResponseItem:
                            var toolCallUpdate = CreateUpdate(new ToolCallContent(outputItemDoneUpdate.Item.Id));
                            toolCallUpdate.Contents.Add(new ToolResultContent(outputItemDoneUpdate.Item.Id) { RawRepresentation = outputItemDoneUpdate.Item });
                            yield return toolCallUpdate;
                            break;

                        case ComputerCallResponseItem computerCall:
                            yield return CreateUpdate(new ToolCallContent(computerCall.CallId) { RawRepresentation = outputItemDoneUpdate.Item });
                            break;

                        case ComputerCallOutputResponseItem computerCallOutput:
                            yield return CreateUpdate(new ToolResultContent(computerCallOutput.CallId) { RawRepresentation = computerCallOutput });
                            break;

                        // For everything else, yield an AIContent for the ResponseItem.
                        default:
                            yield return CreateUpdate(new AIContent { RawRepresentation = outputItemDoneUpdate.Item });
                            break;
                    }
                    break;

                case StreamingResponseErrorUpdate errorUpdate:
                    string? errorMessage = errorUpdate.Message;
                    string? errorCode = errorUpdate.Code;
                    string? errorParam = errorUpdate.Param;

                    // Workaround for https://github.com/openai/openai-dotnet/issues/849.
                    // The OpenAI service is sending down error information in a different format
                    // than is documented and thus a different format from what the OpenAI client
                    // library deserializes. Until that's addressed such that the data is correctly
                    // propagated through the OpenAI library, if it looks like the update doesn't
                    // contain the properly deserialized error information, try accessing it
                    // directly from the underlying JSON.
                    {
                        if (string.IsNullOrEmpty(errorMessage))
                        {
                            _ = errorUpdate.Patch.TryGetValue("$.error.message"u8, out errorMessage);
                        }

                        if (string.IsNullOrEmpty(errorCode))
                        {
                            _ = errorUpdate.Patch.TryGetValue("$.error.code"u8, out errorCode);
                        }

                        if (string.IsNullOrEmpty(errorParam))
                        {
                            _ = errorUpdate.Patch.TryGetValue("$.error.param"u8, out errorParam);
                        }
                    }

                    yield return CreateUpdate(new ErrorContent(errorMessage)
                    {
                        ErrorCode = errorCode,
                        Details = errorParam,
                    });
                    break;

                case StreamingResponseRefusalDoneUpdate refusalDone:
                    yield return CreateUpdate(new ErrorContent(refusalDone.Refusal)
                    {
                        ErrorCode = nameof(ResponseContentPart.Refusal),
                    });
                    break;

                default:
                    yield return CreateUpdate();
                    break;
            }
        }

        void UpdateConversationId(string? id, ResponseResult? response = null)
        {
            // Record the service tier and system fingerprint each once if not yet recorded.
            OpenAIClientExtensions.AddOpenAIResponseAttributes(
                response?.ServiceTier?.ToString(), systemFingerprint: null,
                ref serviceTier, ref systemFingerprint);

            storedOutputDisabled |= IsStoredOutputDisabled(options, response);
            if (storedOutputDisabled)
            {
                conversationId = null;
            }
            else
            {
                conversationId ??= id;
            }
        }
    }

    private static ImageGenerationToolResultContent GetImageGenerationResult(StreamingResponseImageGenerationCallPartialImageUpdate update, CreateResponseOptions? options)
    {
        var imageGenTool = options?.Tools.OfType<ImageGenerationTool>().FirstOrDefault();
        var outputType = imageGenTool?.OutputFileFormat?.ToString() ?? "png";

        return new ImageGenerationToolResultContent(update.ItemId)
        {
            RawRepresentation = update,
            Outputs =
            [
                new DataContent(update.PartialImageBytes, $"image/{outputType}")
                {
                    AdditionalProperties = new()
                    {
                        [nameof(update.ItemId)] = update.ItemId,
                        [nameof(update.OutputIndex)] = update.OutputIndex,
                        [nameof(update.PartialImageIndex)] = update.PartialImageIndex
                    }
                }
            ]
        };
    }
}

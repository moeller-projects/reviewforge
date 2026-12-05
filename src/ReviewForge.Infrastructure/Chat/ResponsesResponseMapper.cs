// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI.Responses;

#pragma warning disable SCME0001 // OpenAI JsonPatch APIs are experimental
namespace ReviewForge.Infrastructure.Chat;

/// <summary>Converts OpenAI Responses results and content into chat responses.</summary>
internal static class ResponsesResponseMapper
{
    // AdditionalProperties key used to roundtrip a reasoning item's service-assigned id. Unlike
    // RawRepresentation, AdditionalProperties survives both content coalescing and JSON serialization of the
    // chat history, so the id is available when reconstructing the reasoning item for a subsequent request.
    // Stateless (store=false) resume of encrypted reasoning requires this id or the service rejects the item.
    internal const string ReasoningItemIdKey = "reasoningItemId";

    internal static ChatResponse FromOpenAIResponse(ResponseResult responseResult, CreateResponseOptions? openAIOptions, string? conversationId)
    {
        OpenAIClientExtensions.AddOpenAIResponseAttributes(responseResult.ServiceTier?.ToString(), systemFingerprint: null);

        // Convert and return the results.
        ChatResponse response = new()
        {
            ConversationId = IsStoredOutputDisabled(openAIOptions, responseResult) ? null : (conversationId ?? responseResult.Id),
            CreatedAt = responseResult.CreatedAt,
            ContinuationToken = CreateContinuationToken(responseResult),
            FinishReason = AsFinishReason(responseResult.IncompleteStatusDetails?.Reason),
            ModelId = responseResult.Model,
            RawRepresentation = responseResult,
            ResponseId = responseResult.Id,
            Usage = ToUsageDetails(responseResult),
        };

        if (!string.IsNullOrEmpty(responseResult.EndUserId))
        {
            (response.AdditionalProperties ??= [])[nameof(responseResult.EndUserId)] = responseResult.EndUserId;
        }

        if (responseResult.Error is not null)
        {
            (response.AdditionalProperties ??= [])[nameof(responseResult.Error)] = responseResult.Error;
        }

        if (responseResult.OutputItems is not null)
        {
            response.Messages = [.. ToChatMessages(responseResult.OutputItems, openAIOptions)];

            if (response.Messages.LastOrDefault() is { } lastMessage && responseResult.Error is { } error)
            {
                lastMessage.Contents.Add(new ErrorContent(error.Message) { ErrorCode = error.Code.ToString() });
            }

            foreach (var message in response.Messages)
            {
                message.CreatedAt ??= responseResult.CreatedAt;
            }
        }

        if (responseResult.SafetyIdentifier is not null)
        {
            (response.AdditionalProperties ??= [])[nameof(responseResult.SafetyIdentifier)] = responseResult.SafetyIdentifier;
        }

        return response;
    }

    internal static IEnumerable<ChatMessage> ToChatMessages(IEnumerable<ResponseItem> items, CreateResponseOptions? options = null)
    {
        ChatMessage? message = null;
        Dictionary<string, ToolApprovalRequestContent>? mcpApprovalRequests = null;

        foreach (ResponseItem outputItem in items)
        {
            message ??= new(ChatRole.Assistant, (string?)null);

            switch (outputItem)
            {
                case MessageResponseItem messageItem:
                    if (message.MessageId is not null && message.MessageId != messageItem.Id)
                    {
                        yield return message;
                        message = new ChatMessage();
                    }

                    message.MessageId = messageItem.Id;
                    message.RawRepresentation = messageItem;
                    message.Role = AsChatRole(messageItem.Role);
                    ((List<AIContent>)message.Contents).AddRange(ToAIContents(messageItem.Content));
                    break;

                case ReasoningResponseItem reasoningItem:
                    message.Contents.Add(CreateReasoningContent(reasoningItem.GetSummaryText(), reasoningItem.EncryptedContent, reasoningItem.Id, outputItem));
                    break;

                case FunctionCallResponseItem functionCall:
                    var fcc = OpenAIClientExtensions.ParseCallContent(functionCall.FunctionArguments, functionCall.CallId, functionCall.FunctionName);
                    fcc.RawRepresentation = outputItem;
                    message.Contents.Add(fcc);
                    break;

                case FunctionCallOutputResponseItem functionCallOutputItem:
                    message.Contents.Add(new FunctionResultContent(functionCallOutputItem.CallId, functionCallOutputItem.FunctionOutput) { RawRepresentation = functionCallOutputItem });
                    break;

                case McpToolCallItem mtci:
                    AddMcpToolCallContent(mtci, message.Contents);
                    break;

                case McpToolCallApprovalRequestItem mtcari:
                    // We are reusing the mtcari.Id as the McpServerToolCallContent.CallId since we don't have one yet.
                    var approvalRequest = new ToolApprovalRequestContent(mtcari.Id, new McpServerToolCallContent(mtcari.Id, mtcari.ToolName, mtcari.ServerLabel)
                    {
                        Arguments = JsonSerializer.Deserialize(mtcari.ToolArguments, OpenAIJsonContext.Default.IDictionaryStringObject),
                        RawRepresentation = mtcari,
                    })
                    {
                        RawRepresentation = mtcari,
                    };

                    // Store for correlation with responses.
                    (mcpApprovalRequests ??= new())[mtcari.Id] = approvalRequest;
                    message.Contents.Add(approvalRequest);
                    break;

                case McpToolCallApprovalResponseItem mtcari
                    when mcpApprovalRequests?.TryGetValue(mtcari.ApprovalRequestId, out ToolApprovalRequestContent? request) is true:
                    _ = mcpApprovalRequests.Remove(mtcari.ApprovalRequestId);

                    // Correlate with the original request to reuse its ToolCall.
                    // McpToolCallApprovalResponseItem without a correlated request falls through to default.
                    message.Contents.Add(new ToolApprovalResponseContent(
                        mtcari.ApprovalRequestId,
                        mtcari.Approved,
                        request.ToolCall)
                    {
                        RawRepresentation = mtcari,
                    });
                    break;

                case CodeInterpreterCallResponseItem cicri:
                    message.Contents.Add(new CodeInterpreterToolCallContent(cicri.Id)
                    {
                        Inputs = !string.IsNullOrWhiteSpace(cicri.Code) ? [new DataContent(Encoding.UTF8.GetBytes(cicri.Code), OpenAIClientExtensions.PythonMediaType)] : null,

                        // We purposefully do not set the RawRepresentation on the CodeInterpreterToolCallContent, only on the CodeInterpreterToolResultContent, to avoid
                        // the same CodeInterpreterCallResponseItem being included on two different AIContent instances. When these are roundtripped, we want only one
                        // CodeInterpreterCallResponseItem sent back for the pair.
                    });

                    message.Contents.Add(CreateCodeInterpreterResultContent(cicri));
                    break;

                case ImageGenerationCallResponseItem imageGenItem:
                    AddImageGenerationContents(imageGenItem, options, message.Contents);
                    break;

                case WebSearchCallResponseItem wscri:
                    message.Contents.Add(new WebSearchToolCallContent(wscri.Id)
                    {
                        Queries = GetWebSearchQueries(wscri),

                        // We purposefully do not set the RawRepresentation on the WebSearchToolCallContent, only on the WebSearchToolResultContent, to avoid
                        // the same WebSearchCallResponseItem being included on two different AIContent instances. When these are roundtripped, we want only one
                        // WebSearchCallResponseItem sent back for the pair.
                    });

                    message.Contents.Add(new WebSearchToolResultContent(wscri.Id)
                    {
                        Outputs = GetWebSearchSources(wscri),
                        RawRepresentation = wscri,
                    });
                    break;

                // These tool types don't have dedicated AIContent-derived types. We use the base ToolCallContent/ToolResultContent
                // to represent them, with the original ResponseItem accessible via RawRepresentation for type-specific data.
                case FileSearchCallResponseItem:
                    message.Contents.Add(new ToolCallContent(outputItem.Id));
                    message.Contents.Add(new ToolResultContent(outputItem.Id) { RawRepresentation = outputItem });
                    break;

                case ComputerCallResponseItem computerCall:
                    message.Contents.Add(new ToolCallContent(computerCall.CallId) { RawRepresentation = computerCall });
                    break;

                case ComputerCallOutputResponseItem computerCallOutput:
                    message.Contents.Add(new ToolResultContent(computerCallOutput.CallId) { RawRepresentation = computerCallOutput });
                    break;

                case ApplyPatchCallItem patchCall:
                    message.Contents.Add(new ToolCallContent(patchCall.CallId) { RawRepresentation = patchCall });
                    break;

                case ApplyPatchCallOutputItem patchCallOutput:
                    message.Contents.Add(new ToolResultContent(patchCallOutput.CallId) { RawRepresentation = patchCallOutput });
                    break;

                default:
                    message.Contents.Add(new() { RawRepresentation = outputItem });
                    break;
            }
        }

        if (message is not null)
        {
            yield return message;
        }
    }

    /// <summary>
    /// Determines whether stored output is disabled, either via the request options
    /// or by checking the actual response's "store" field via Patch.
    /// </summary>
    internal static bool IsStoredOutputDisabled(CreateResponseOptions? options, ResponseResult? response) =>
        options?.StoredOutputEnabled is false ||
        (response is not null && response.Patch.TryGetValue("$.store"u8, out bool store) && !store);

    /// <summary>Creates a <see cref="ChatRole"/> from a <see cref="MessageRole"/>.</summary>
    internal static ChatRole AsChatRole(MessageRole? role) =>
        role switch
        {
            MessageRole.System => ChatRole.System,
            MessageRole.Developer => OpenAIClientExtensions.ChatRoleDeveloper,
            MessageRole.User => ChatRole.User,
            _ => ChatRole.Assistant,
        };

    /// <summary>Creates a <see cref="TextReasoningContent"/>, stashing the reasoning item's id (when available)
    /// in <see cref="AIContent.AdditionalProperties"/> so it roundtrips back to the service.</summary>
    internal static TextReasoningContent CreateReasoningContent(string? text, string? protectedData, string? itemId, object? rawRepresentation = null)
    {
        TextReasoningContent content = new(text)
        {
            ProtectedData = protectedData,
            RawRepresentation = rawRepresentation,
        };

        if (!string.IsNullOrEmpty(itemId))
        {
            (content.AdditionalProperties ??= [])[ReasoningItemIdKey] = itemId;
        }

        return content;
    }

    /// <summary>Creates a <see cref="ChatFinishReason"/> from a <see cref="ResponseIncompleteStatusReason"/>.</summary>
    internal static ChatFinishReason? AsFinishReason(ResponseIncompleteStatusReason? statusReason) =>
        statusReason == ResponseIncompleteStatusReason.ContentFilter ? ChatFinishReason.ContentFilter :
        statusReason == ResponseIncompleteStatusReason.MaxOutputTokens ? ChatFinishReason.Length :
        null;

    /// <summary>Extract usage details from a <see cref="ResponseResult"/> into a <see cref="UsageDetails"/>.</summary>
    internal static UsageDetails? ToUsageDetails(ResponseResult? responseResult)
    {
        UsageDetails? ud = null;
        if (responseResult?.Usage is { } usage)
        {
            ud = new()
            {
                InputTokenCount = usage.InputTokenCount,
                OutputTokenCount = usage.OutputTokenCount,
                TotalTokenCount = usage.TotalTokenCount,
                CachedInputTokenCount = usage.InputTokenDetails?.CachedTokenCount,
                ReasoningTokenCount = usage.OutputTokenDetails?.ReasoningTokenCount,
            };
        }

        return ud;
    }

    /// <summary>Converts a <see cref="UsageDetails"/> to a <see cref="ResponseTokenUsage"/>.</summary>
    internal static ResponseTokenUsage? ToResponseTokenUsage(UsageDetails? usageDetails)
    {
        ResponseTokenUsage? rtu = null;
        if (usageDetails is not null)
        {
            rtu = new()
            {
                InputTokenCount = (int?)usageDetails.InputTokenCount ?? 0,
                OutputTokenCount = (int?)usageDetails.OutputTokenCount ?? 0,
                TotalTokenCount = (int?)usageDetails.TotalTokenCount ?? 0,
                InputTokenDetails = new(),
                OutputTokenDetails = new(),
            };

            if (usageDetails.AdditionalCounts is { } additionalCounts)
            {
                if (additionalCounts.TryGetValue($"{nameof(ResponseTokenUsage.InputTokenDetails)}.{nameof(ResponseInputTokenUsageDetails.CachedTokenCount)}", out long cachedTokenCount))
                {
                    rtu.InputTokenDetails.CachedTokenCount = checked((int)cachedTokenCount);
                }

                if (additionalCounts.TryGetValue($"{nameof(ResponseTokenUsage.OutputTokenDetails)}.{nameof(ResponseOutputTokenUsageDetails.ReasoningTokenCount)}", out long reasoningTokenCount))
                {
                    rtu.OutputTokenDetails.ReasoningTokenCount = checked((int)reasoningTokenCount);
                }
            }
        }

        return rtu;
    }

    /// <summary>Convert a sequence of <see cref="ResponseContentPart"/>s to a list of <see cref="AIContent"/>.</summary>
    private static List<AIContent> ToAIContents(IEnumerable<ResponseContentPart> contents)
    {
        List<AIContent> results = [];

        foreach (ResponseContentPart part in contents)
        {
            AIContent content;
            switch (part.Kind)
            {
                case ResponseContentPartKind.InputText or ResponseContentPartKind.OutputText:
                    TextContent text = new(part.Text);
                    PopulateAnnotations(part, text);
                    content = text;
                    break;

                case ResponseContentPartKind.InputFile or ResponseContentPartKind.InputImage:
                    if (!string.IsNullOrWhiteSpace(part.InputImageFileId))
                    {
                        content = new HostedFileContent(part.InputImageFileId) { MediaType = "image/*" };
                    }
                    else if (!string.IsNullOrWhiteSpace(part.InputFileId))
                    {
                        content = new HostedFileContent(part.InputFileId) { Name = part.InputFilename };
                    }
                    else if (part.InputFileBytes is not null)
                    {
                        content = new DataContent(part.InputFileBytes, part.InputFileBytesMediaType ?? "application/octet-stream") { Name = part.InputFilename };
                    }
                    else if (part.InputImageUri is { } inputImageUrl)
                    {
                        if (inputImageUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                        {
                            content = new DataContent(inputImageUrl);
                        }
                        else if (Uri.TryCreate(inputImageUrl, UriKind.Absolute, out Uri? imageUri))
                        {
                            content = new UriContent(imageUri, OpenAIClientExtensions.ImageUriToMediaType(imageUri));
                        }
                        else
                        {
                            goto default;
                        }
                    }
                    else
                    {
                        goto default;
                    }

                    break;

                case ResponseContentPartKind.Refusal:
                    content = new ErrorContent(part.Refusal)
                    {
                        ErrorCode = nameof(ResponseContentPartKind.Refusal),
                    };
                    break;

                default:
                    content = new();
                    break;
            }

            content.RawRepresentation = part;
            results.Add(content);
        }

        return results;
    }

    /// <summary>Converts any annotations from <paramref name="source"/> and stores them in <paramref name="destination"/>.</summary>
    internal static void PopulateAnnotations(ResponseContentPart source, AIContent destination)
    {
        if (source.OutputTextAnnotations is { Count: > 0 })
        {
            foreach (var ota in source.OutputTextAnnotations)
            {
                CitationAnnotation ca = new()
                {
                    RawRepresentation = ota,
                };

                switch (ota)
                {
                    case ContainerFileCitationMessageAnnotation cfcma:
                        ca.AnnotatedRegions = [new TextSpanAnnotatedRegion { StartIndex = cfcma.StartIndex, EndIndex = cfcma.EndIndex }];
                        ca.FileId = cfcma.FileId;
                        ca.Title = cfcma.Filename;
                        break;

                    case FilePathMessageAnnotation fpma:
                        ca.FileId = fpma.FileId;
                        break;

                    case FileCitationMessageAnnotation fcma:
                        ca.FileId = fcma.FileId;
                        ca.Title = fcma.Filename;
                        break;

                    case UriCitationMessageAnnotation ucma:
                        ca.AnnotatedRegions = [new TextSpanAnnotatedRegion { StartIndex = ucma.StartIndex, EndIndex = ucma.EndIndex }];
                        ca.Url = ucma.Uri;
                        ca.Title = ucma.Title;
                        break;
                }

                (destination.Annotations ??= []).Add(ca);
            }
        }
    }

    /// <summary>
    /// Extracts web search queries from a <see cref="WebSearchCallResponseItem"/>.
    /// </summary>
    internal static List<string>? GetWebSearchQueries(WebSearchCallResponseItem wscri)
    {
        if (wscri.Action is WebSearchSearchAction searchAction)
        {
            if (searchAction.Queries is { Count: > 0 } queries)
            {
                return [.. queries];
            }

#pragma warning disable CS0618 // Query is deprecated in favor of Queries; used here as a fallback
            if (searchAction.Query is not null)
            {
                return [searchAction.Query];
            }
#pragma warning restore CS0618
        }

        return null;
    }

    /// <summary>
    /// Extracts web search sources from a <see cref="WebSearchCallResponseItem"/> when available.
    /// Sources are present when the developer opts in via <c>include: ["web_search_call.action.sources"]</c>.
    /// </summary>
    internal static List<AIContent>? GetWebSearchSources(WebSearchCallResponseItem wscri)
    {
        if (wscri.Action is not WebSearchSearchAction { Sources.Count: > 0 } searchAction)
        {
            return null;
        }

        List<AIContent>? results = null;
        foreach (var source in searchAction.Sources)
        {
            if (source is WebSearchActionUriSource { Uri: not null } uriSource)
            {
                (results ??= []).Add(new UriContent(uriSource.Uri, "text/html")
                {
                    RawRepresentation = uriSource,
                });
            }
        }

        return results;
    }

    /// <summary>Adds new <see cref="AIContent"/> for the specified <paramref name="mtci"/> into <paramref name="contents"/>.</summary>
    internal static void AddMcpToolCallContent(McpToolCallItem mtci, IList<AIContent> contents)
    {
        contents.Add(new McpServerToolCallContent(mtci.Id, mtci.ToolName, mtci.ServerLabel)
        {
            Arguments = JsonSerializer.Deserialize(mtci.ToolArguments, OpenAIJsonContext.Default.IDictionaryStringObject),

            // We purposefully do not set the RawRepresentation on the McpServerToolCallContent, only on the McpServerToolResultContent, to avoid
            // the same McpToolCallItem being included on two different AIContent instances. When these are roundtripped, we want only one
            // McpToolCallItem sent back for the pair.
        });

        contents.Add(new McpServerToolResultContent(mtci.Id)
        {
            RawRepresentation = mtci,
            Outputs = [mtci.Error is not null ?
                new ErrorContent(mtci.Error.ToString()) :
                new TextContent(mtci.ToolOutput)],
        });
    }

    /// <summary>Creates a <see cref="CodeInterpreterToolResultContent"/> for the specified <paramref name="cicri"/>.</summary>
    internal static CodeInterpreterToolResultContent CreateCodeInterpreterResultContent(CodeInterpreterCallResponseItem cicri)
    {
        List<AIContent>? outputContents = null;

        if (cicri.Outputs is { Count: > 0 } outputs)
        {
            outputContents = [];
            foreach (var o in outputs)
            {
                switch (o)
                {
                    case CodeInterpreterCallImageOutput cicio:
                        outputContents.Add(new UriContent(cicio.ImageUri, OpenAIClientExtensions.ImageUriToMediaType(cicio.ImageUri)) { RawRepresentation = cicio });
                        break;

                    case CodeInterpreterCallLogsOutput ciclo:
                        outputContents.Add(new TextContent(ciclo.Logs) { RawRepresentation = ciclo });
                        break;

                    default:
                        // The SDK doesn't publicly expose file output types, so try to extract
                        // file references from the raw JSON via the Patch property.
                        AddHostedFileContents(outputContents, o, cicri.ContainerId);
                        break;
                }
            }

            if (outputContents.Count == 0)
            {
                outputContents = null;
            }
        }

        return new(cicri.Id)
        {
            Outputs = outputContents,
            RawRepresentation = cicri,
        };
    }

    /// <summary>
    /// Tries to extract file references from an unknown <see cref="CodeInterpreterCallOutput"/> by
    /// reading its JSON data via the <see cref="CodeInterpreterCallOutput.Patch"/> property.
    /// </summary>
    private static void AddHostedFileContents(List<AIContent> contents, CodeInterpreterCallOutput output, string? containerId)
    {
        // Try to read a "files" array from the output's raw JSON. The OpenAI API returns file outputs
        // with a "files" array containing objects with "file_id" and "mime_type" properties, but the
        // SDK doesn't expose a public type for them.
        if (!output.Patch.TryGetJson("$.files"u8, out ReadOnlyMemory<byte> filesJson))
        {
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(filesJson);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            foreach (var fileElement in doc.RootElement.EnumerateArray())
            {
                string? fileId =
                    (fileElement.TryGetProperty("file_id", out var idProp) ? idProp.GetString() : null) ??
                    (fileElement.TryGetProperty("id", out idProp) ? idProp.GetString() : null);

                if (fileId is null)
                {
                    continue;
                }

                string? mimeType = fileElement.TryGetProperty("mime_type", out var mimeProp) ? mimeProp.GetString() : null;

                var hfc = new HostedFileContent(fileId) { MediaType = mimeType, RawRepresentation = output };
                if (containerId is not null)
                {
                    hfc.Scope = containerId;
                }

                contents.Add(hfc);
            }
        }
    }

    private static void AddImageGenerationContents(ImageGenerationCallResponseItem outputItem, CreateResponseOptions? options, IList<AIContent> contents)
    {
        contents.Add(new ImageGenerationToolCallContent(outputItem.Id));
        contents.Add(CreateImageGenerationResultContent(outputItem, options));
    }

    internal static ImageGenerationToolResultContent CreateImageGenerationResultContent(ImageGenerationCallResponseItem outputItem, CreateResponseOptions? options)
    {
        var imageGenTool = options?.Tools.OfType<ImageGenerationTool>().FirstOrDefault();
        string outputFormat = imageGenTool?.OutputFileFormat?.ToString() ?? "png";

        return new ImageGenerationToolResultContent(outputItem.Id)
        {
            RawRepresentation = outputItem,
            Outputs = [new DataContent(outputItem.ImageResultBytes, $"image/{outputFormat}")]
        };
    }

    internal static ResponsesClientContinuationToken? CreateContinuationToken(ResponseResult responseResult) =>
        CreateContinuationToken(
            responseId: responseResult.Id,
            responseStatus: responseResult.Status,
            isBackgroundModeEnabled: responseResult.BackgroundModeEnabled);

    internal static ResponsesClientContinuationToken? CreateContinuationToken(
        string responseId,
        ResponseStatus? responseStatus,
        bool? isBackgroundModeEnabled,
        int? updateSequenceNumber = null)
    {
        if (isBackgroundModeEnabled is not true)
        {
            return null;
        }

        // Returns a continuation token for in-progress or queued responses as they are not yet complete.
        // Also returns a continuation token if there is no status but there is a sequence number,
        // which can occur for certain streaming updates related to response content part updates: response.content_part.*,
        // response.output_text.*
        if ((responseStatus is ResponseStatus.InProgress or ResponseStatus.Queued) ||
            (responseStatus is null && updateSequenceNumber is not null))
        {
            return new ResponsesClientContinuationToken(responseId)
            {
                SequenceNumber = updateSequenceNumber,
            };
        }

        // For all other statuses: completed, failed, canceled, incomplete
        // return null to indicate the operation is finished allowing the caller
        // to stop and access the final result, failure details, reason for incompletion, etc.
        return null;
    }
}

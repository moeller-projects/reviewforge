// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Responses;
using static ReviewForge.Infrastructure.Chat.ResponsesChatClientAdapter;

#pragma warning disable S1226 // Tool-search lookups are initialized lazily when omitted
#pragma warning disable SA1204 // Static elements should appear before instance elements
#pragma warning disable SCME0001 // OpenAI JsonPatch APIs are experimental
namespace ReviewForge.Infrastructure.Chat;

/// <summary>Converts chat options, tools and history into OpenAI Responses requests.</summary>
internal static class ResponsesRequestMapper
{
    internal static ResponseTool? ToResponseTool(AITool tool, ChatOptions? options = null, ToolSearchLookup? toolSearchLookup = null)
    {
        switch (tool)
        {
            case ResponseToolAITool rtat:
                return rtat.Tool;

            case AIFunctionDeclaration aiFunction:
                var functionTool = ToResponseTool(aiFunction, options);
                if ((toolSearchLookup ??= ToolSearchLookup.Create(options?.Tools)).IsDeferred(aiFunction.Name))
                {
                    functionTool.Patch.Set("$.defer_loading"u8, "true"u8);
                }

                return functionTool;

            case HostedToolSearchTool:
                // Workaround: The OpenAI .NET SDK doesn't yet expose a ToolSearchTool type.
                // See https://github.com/openai/openai-dotnet/issues/1053
                return ModelReaderWriter.Read<ResponseTool>(BinaryData.FromString("""{"type": "tool_search"}"""), ModelReaderWriterOptions.Json, OpenAIContext.Default)!;

            case HostedWebSearchTool webSearchTool:
                return new WebSearchTool
                {
                    Filters = webSearchTool.GetProperty<WebSearchToolFilters?>(nameof(WebSearchTool.Filters)),
                    SearchContextSize = webSearchTool.GetProperty<WebSearchToolContextSize?>(nameof(WebSearchTool.SearchContextSize)),
                    UserLocation = webSearchTool.GetProperty<WebSearchToolLocation?>(nameof(WebSearchTool.UserLocation)),
                };

            case HostedFileSearchTool fileSearchTool:
                return new FileSearchTool(fileSearchTool.Inputs?.OfType<HostedVectorStoreContent>().Select(c => c.VectorStoreId) ?? [])
                {
                    Filters = fileSearchTool.GetProperty<BinaryData?>(nameof(FileSearchTool.Filters)),
                    MaxResultCount = fileSearchTool.MaximumResultCount,
                    RankingOptions = fileSearchTool.GetProperty<FileSearchToolRankingOptions?>(nameof(FileSearchTool.RankingOptions)),
                };

            case HostedCodeInterpreterTool codeTool:
                return new CodeInterpreterTool(
                    new(codeTool.Inputs?.OfType<HostedFileContent>().Select(f => f.FileId).ToList() is { Count: > 0 } ids ?
                        CodeInterpreterToolContainerConfiguration.CreateAutomaticContainerConfiguration(ids) :
                        new()));

            case HostedImageGenerationTool imageGenerationTool:
                ImageGenerationOptions? igo = imageGenerationTool.Options;
                return new ImageGenerationTool
                {
                    Background = imageGenerationTool.GetProperty<ImageGenerationToolBackground?>(nameof(ImageGenerationTool.Background)),
                    InputFidelity = imageGenerationTool.GetProperty<ImageGenerationToolInputFidelity?>(nameof(ImageGenerationTool.InputFidelity)),
                    InputImageMask = imageGenerationTool.GetProperty<ImageGenerationToolInputImageMask?>(nameof(ImageGenerationTool.InputImageMask)),
                    Model = igo?.ModelId,
                    ModerationLevel = imageGenerationTool.GetProperty<ImageGenerationToolModerationLevel?>(nameof(ImageGenerationTool.ModerationLevel)),
                    OutputCompressionFactor = imageGenerationTool.GetProperty<int?>(nameof(ImageGenerationTool.OutputCompressionFactor)),
                    OutputFileFormat = igo?.MediaType is { } mediaType ?
                        mediaType switch
                        {
                            "image/png" => ImageGenerationToolOutputFileFormat.Png,
                            "image/jpeg" => ImageGenerationToolOutputFileFormat.Jpeg,
                            "image/webp" => ImageGenerationToolOutputFileFormat.Webp,

                            // The SDK defines nullable and non-nullable op_Implicit conversions from string. Force a nullable result so
                            // null does not bind to the non-nullable conversion, which throws ArgumentNullException.
                            _ => (ImageGenerationToolOutputFileFormat?)null,
                        } :
                        null,
                    PartialImageCount = igo?.StreamingCount,
                    Quality = imageGenerationTool.GetProperty<ImageGenerationToolQuality?>(nameof(ImageGenerationTool.Quality)),
                    Size = igo?.ImageSize is { } size ?
                        new ImageGenerationToolSize(size.Width, size.Height) :
                        null,
                };

            case HostedMcpServerTool mcpTool:
                bool isUrl = Uri.TryCreate(mcpTool.ServerAddress, UriKind.Absolute, out Uri? serverAddressUrl);
                McpTool responsesMcpTool = isUrl ?
                    new McpTool(mcpTool.ServerName, serverAddressUrl!) :
                    new McpTool(mcpTool.ServerName, new McpToolConnectorId(mcpTool.ServerAddress));

                responsesMcpTool.ServerDescription = mcpTool.ServerDescription;

                if (isUrl)
                {
                    if (mcpTool.Headers is { Count: > 0 })
                    {
                        responsesMcpTool.Headers = mcpTool.Headers;
                    }
                }
                else
                {
                    // For connectors: extract Bearer token from Headers and set as AuthorizationToken.
                    // Use case-insensitive comparison since auth scheme is case-insensitive per RFC 7235.
                    // Allow flexible whitespace in the header value.
                    if (mcpTool.Headers?.TryGetValue("Authorization", out string? authHeader) is true &&
                        authHeader.AsSpan().Trim() is { Length: > 0 } trimmedAuthHeader &&
                        trimmedAuthHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        responsesMcpTool.AuthorizationToken = trimmedAuthHeader.Slice("Bearer ".Length).TrimStart().ToString();
                    }
                }

                if (mcpTool.AllowedTools is not null)
                {
                    responsesMcpTool.AllowedTools = new();
                    AddAllMcpFilters(mcpTool.AllowedTools, responsesMcpTool.AllowedTools);
                }

                switch (mcpTool.ApprovalMode)
                {
                    case HostedMcpServerToolAlwaysRequireApprovalMode:
                        responsesMcpTool.ToolCallApprovalPolicy = new McpToolCallApprovalPolicy(DefaultMcpToolCallApprovalPolicy.AlwaysRequireApproval);
                        break;

                    case HostedMcpServerToolNeverRequireApprovalMode:
                        responsesMcpTool.ToolCallApprovalPolicy = new McpToolCallApprovalPolicy(DefaultMcpToolCallApprovalPolicy.NeverRequireApproval);
                        break;

                    case HostedMcpServerToolRequireSpecificApprovalMode specificMode:
                        responsesMcpTool.ToolCallApprovalPolicy = new McpToolCallApprovalPolicy(new CustomMcpToolCallApprovalPolicy());

                        if (specificMode.AlwaysRequireApprovalToolNames is { Count: > 0 } alwaysRequireToolNames)
                        {
                            responsesMcpTool.ToolCallApprovalPolicy.CustomPolicy.ToolsAlwaysRequiringApproval = new();
                            AddAllMcpFilters(alwaysRequireToolNames, responsesMcpTool.ToolCallApprovalPolicy.CustomPolicy.ToolsAlwaysRequiringApproval);
                        }

                        if (specificMode.NeverRequireApprovalToolNames is { Count: > 0 } neverRequireToolNames)
                        {
                            responsesMcpTool.ToolCallApprovalPolicy.CustomPolicy.ToolsNeverRequiringApproval = new();
                            AddAllMcpFilters(neverRequireToolNames, responsesMcpTool.ToolCallApprovalPolicy.CustomPolicy.ToolsNeverRequiringApproval);
                        }

                        break;
                }

                if ((toolSearchLookup ??= ToolSearchLookup.Create(options?.Tools)).IsDeferred(mcpTool.ServerName))
                {
                    responsesMcpTool.Patch.Set("$.defer_loading"u8, "true"u8);
                }

                return responsesMcpTool;

            default:
                return null;
        }
    }

    internal static FunctionTool ToResponseTool(AIFunctionDeclaration aiFunction, ChatOptions? options = null)
    {
        bool? strictModeEnabled =
            OpenAIClientExtensions.HasStrict(aiFunction.AdditionalProperties) ??
            OpenAIClientExtensions.HasStrict(options?.AdditionalProperties);

        return new FunctionTool(
            aiFunction.Name,
            OpenAIClientExtensions.ToOpenAIFunctionParameters(aiFunction, strictModeEnabled),
            strictModeEnabled)
        {
            FunctionDescription = aiFunction.Description,
        };
    }

    /// <summary>
    /// Builds a <c>{"type":"namespace"}</c> <see cref="ResponseTool"/> from a name and set of tools.
    /// The OpenAI .NET SDK doesn't expose a NamespaceTool type, so we construct the JSON manually.
    /// </summary>
    internal static ResponseTool ToNamespaceResponseTool(string name, string? description, IEnumerable<ResponseTool> namespacedTools)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("type"u8, "namespace"u8);
            writer.WriteString("name"u8, name);

            if (!string.IsNullOrEmpty(description))
            {
                writer.WriteString("description"u8, description);
            }

            writer.WriteStartArray("tools"u8);
            foreach (var namespacedTool in namespacedTools)
            {
                var toolData = ModelReaderWriter.Write(namespacedTool, ModelReaderWriterOptions.Json, OpenAIContext.Default);
                using var doc = JsonDocument.Parse(toolData);
                doc.RootElement.WriteTo(writer);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return ModelReaderWriter.Read<ResponseTool>(BinaryData.FromBytes(stream.ToArray()), ModelReaderWriterOptions.Json, OpenAIContext.Default)!;
    }

    /// <summary>Converts a <see cref="ChatOptions"/> to a <see cref="CreateResponseOptions"/>.</summary>
    internal static CreateResponseOptions AsCreateResponseOptions(
        IChatClient client, string? defaultModelId, ChatOptions? options, out string? openAIConversationId)
    {
        openAIConversationId = null;

        if (options is null)
        {
            return new()
            {
                Model = defaultModelId,
            };
        }

        bool hasRawRco = false;
        if (options.RawRepresentationFactory?.Invoke(client) is CreateResponseOptions result)
        {
            hasRawRco = true;
        }
        else
        {
            result = new();
        }

        result.BackgroundModeEnabled ??= options.AllowBackgroundResponses;
        result.MaxOutputTokenCount ??= options.MaxOutputTokens;
        result.Model ??= options.ModelId ?? defaultModelId;
        result.Temperature ??= options.Temperature;
        result.TopP ??= options.TopP;
        result.ReasoningOptions ??= ToOpenAIResponseReasoningOptions(options.Reasoning);

        // If the CreateResponseOptions.PreviousResponseId is already set (likely rare), then we don't need to do
        // anything with regards to Conversation, because they're mutually exclusive and we would want to ignore
        // ChatOptions.ConversationId regardless of its value. If it's null, we want to examine the CreateResponseOptions
        // instance to see if a conversation ID has already been set on it and use that conversation ID subsequently if
        // it has. If one hasn't been set, but ChatOptions.ConversationId has been set, we'll either set
        // CreateResponseOptions.Conversation if the string represents a conversation ID or else PreviousResponseId.
        if (result.PreviousResponseId is null)
        {
            bool chatOptionsHasOpenAIConversationId = OpenAIClientExtensions.IsConversationId(options.ConversationId);

            if (hasRawRco || chatOptionsHasOpenAIConversationId)
            {
                openAIConversationId = result.ConversationOptions?.ConversationId;
                if (openAIConversationId is null && chatOptionsHasOpenAIConversationId)
                {
                    result.ConversationOptions = new(options.ConversationId);
                    openAIConversationId = options.ConversationId;
                }
            }

            // If we still don't have a conversation ID, and ChatOptions.ConversationId is set, treat it as a response ID.
            if (openAIConversationId is null && options.ConversationId is { } previousResponseId)
            {
                result.PreviousResponseId = previousResponseId;
            }
        }

        if (options.Instructions is { } instructions)
        {
            result.Instructions = string.IsNullOrEmpty(result.Instructions) ?
                instructions :
                $"{result.Instructions}{Environment.NewLine}{instructions}";
        }

        // Populate tools if there are any.
        if (options.Tools is { Count: > 0 } tools)
        {
            ToolSearchLookup toolSearchLookup = ToolSearchLookup.Create(tools);
            Dictionary<ToolSearchLookup.Namespace, List<ResponseTool>>? namespaceGroups = null;
            bool toolSearchAdded = false;

            foreach (AITool tool in tools)
            {
                if (ToResponseTool(tool, options, toolSearchLookup) is { } responseTool)
                {
                    // Avoid sending multiple tool_search entries when callers supply more than one
                    // HostedToolSearchTool; the OpenAI Responses API only accepts one.
                    if (tool is HostedToolSearchTool)
                    {
                        if (toolSearchAdded)
                        {
                            continue;
                        }

                        toolSearchAdded = true;
                    }

                    // When a namespaced HostedToolSearchTool claims this deferred tool,
                    // collect it for later wrapping in a namespace container.
                    string? responseToolName = responseTool is FunctionTool ft ? ft.FunctionName
                        : responseTool is McpTool mcp ? mcp.ServerLabel
                        : null;

                    if (responseToolName is not null
                        && toolSearchLookup.GetNamespace(responseToolName) is { } ns)
                    {
                        namespaceGroups ??= new();
                        if (!namespaceGroups.TryGetValue(ns, out var group))
                        {
                            group = new();
                            namespaceGroups[ns] = group;
                        }

                        group.Add(responseTool);
                        continue;
                    }

                    result.Tools.Add(responseTool);
                }
            }

            if (namespaceGroups is not null)
            {
                foreach (KeyValuePair<ToolSearchLookup.Namespace, List<ResponseTool>> kvp in namespaceGroups)
                {
                    result.Tools.Add(ToNamespaceResponseTool(kvp.Key.Name, kvp.Key.Description, kvp.Value));
                }
            }

            if (result.Tools.Count > 0)
            {
                result.ParallelToolCallsEnabled ??= options.AllowMultipleToolCalls;
            }

            if (result.ToolChoice is null && result.Tools.Count > 0)
            {
                switch (options.ToolMode)
                {
                    case NoneChatToolMode:
                        result.ToolChoice = ResponseToolChoice.CreateNoneChoice();
                        break;

                    case AutoChatToolMode:
                        result.ToolChoice = ResponseToolChoice.CreateAutoChoice();
                        break;

                    case RequiredChatToolMode required:
                        result.ToolChoice = required.RequiredFunctionName is not null ?
                            ResponseToolChoice.CreateFunctionChoice(required.RequiredFunctionName) :
                            ResponseToolChoice.CreateRequiredChoice();
                        break;
                }
            }
        }

        if (result.TextOptions?.TextFormat is null &&
            ToOpenAIResponseTextFormat(options.ResponseFormat, options) is { } newFormat)
        {
            (result.TextOptions ??= new()).TextFormat = newFormat;
        }

        return result;
    }

    internal sealed class ToolSearchLookup
    {
        private static readonly ToolSearchLookup _empty = new(deferAll: false, deferredToolNames: [], namespacedToolNames: []);
        private readonly bool _deferAll;
        private readonly HashSet<string> _deferredToolNames;
        private readonly Dictionary<string, Namespace> _namespacedToolNames;

        private ToolSearchLookup(bool deferAll, HashSet<string> deferredToolNames, Dictionary<string, Namespace> namespacedToolNames)
        {
            _deferAll = deferAll;
            _deferredToolNames = deferredToolNames;
            _namespacedToolNames = namespacedToolNames;
        }

        public static ToolSearchLookup Create(IList<AITool>? tools)
        {
            if (tools is not { Count: > 0 })
            {
                return _empty;
            }

            HashSet<string> functionAndMcpToolNames = new(
                tools.Select(
                    static tool => tool switch
                    {
                        AIFunctionDeclaration aiFunction => aiFunction.Name,
                        HostedMcpServerTool mcpTool => mcpTool.ServerName,
                        _ => null,
                    })
                .OfType<string>(),
                StringComparer.Ordinal);

            if (functionAndMcpToolNames.Count == 0)
            {
                return _empty;
            }

            bool deferAll = false;
            HashSet<string> deferredToolNames = new(StringComparer.Ordinal);
            Dictionary<string, Namespace> namespacedToolNames = new(StringComparer.Ordinal);
            Dictionary<string, Namespace> namespacesByName = new(StringComparer.Ordinal);
            HashSet<string> unclaimedToolNames = new(functionAndMcpToolNames, StringComparer.Ordinal);

            foreach (AITool tool in tools)
            {
                if (tool is not HostedToolSearchTool toolSearch)
                {
                    continue;
                }

                if (toolSearch.DeferredTools is not { } deferredTools)
                {
                    deferAll = true;
                    deferredToolNames.UnionWith(functionAndMcpToolNames);

                    if (toolSearch.Namespace is { } nsName && unclaimedToolNames.Count > 0)
                    {
                        Namespace ns = GetOrCreateNamespace(namespacesByName, nsName, toolSearch.NamespaceDescription);
                        foreach (string toolName in unclaimedToolNames)
                        {
                            namespacedToolNames[toolName] = ns;
                        }

                        unclaimedToolNames.Clear();
                    }

                    continue;
                }

                foreach (string deferredTool in deferredTools)
                {
                    if (!functionAndMcpToolNames.Contains(deferredTool))
                    {
                        continue;
                    }

                    _ = deferredToolNames.Add(deferredTool);
                    if (toolSearch.Namespace is { } nsName && unclaimedToolNames.Remove(deferredTool))
                    {
                        namespacedToolNames[deferredTool] = GetOrCreateNamespace(namespacesByName, nsName, toolSearch.NamespaceDescription);
                    }
                }
            }

            return new(deferAll, deferredToolNames, namespacedToolNames);
        }

        public bool IsDeferred(string toolName) =>
            _deferAll || _deferredToolNames.Contains(toolName);

        public Namespace? GetNamespace(string toolName) =>
            _namespacedToolNames.TryGetValue(toolName, out Namespace? ns) ? ns : null;

        // Prefers the first non-empty description supplied for a given namespace name; later
        // HostedToolSearchTool instances may upgrade a previously-empty description but cannot
        // overwrite one that's already set.
        private static Namespace GetOrCreateNamespace(Dictionary<string, Namespace> namespacesByName, string name, string? description)
        {
            if (!namespacesByName.TryGetValue(name, out Namespace? existing))
            {
                existing = new Namespace(name) { Description = description };
                namespacesByName[name] = existing;
            }
            else if (string.IsNullOrEmpty(existing.Description))
            {
                existing.Description = description;
            }

            return existing;
        }

        // A class (not a record) so that all entries in _namespacedToolNames sharing a namespace
        // name reference the same instance; updating Description in place propagates to every
        // tool already grouped under it.
        internal sealed class Namespace
        {
            public Namespace(string name)
            {
                Name = name;
            }

            public string Name { get; }
            public string? Description { get; set; }
        }
    }

    internal static ResponseTextFormat? ToOpenAIResponseTextFormat(ChatResponseFormat? format, ChatOptions? options = null) =>
        format switch
        {
            ChatResponseFormatText => ResponseTextFormat.CreateTextFormat(),

            ChatResponseFormatJson jsonFormat when OpenAIClientExtensions.StrictSchemaTransformCache.GetOrCreateTransformedSchema(jsonFormat) is { } jsonSchema =>
                ResponseTextFormat.CreateJsonSchemaFormat(
                    jsonFormat.SchemaName ?? "json_schema",
                    BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(jsonSchema, OpenAIJsonContext.Default.JsonElement)),
                    jsonFormat.SchemaDescription,
                    OpenAIClientExtensions.HasStrict(options?.AdditionalProperties)),

            ChatResponseFormatJson => ResponseTextFormat.CreateJsonObjectFormat(),

            _ => null,
        };

    private static ResponseReasoningOptions? ToOpenAIResponseReasoningOptions(ReasoningOptions? reasoning)
    {
        if (reasoning is null)
        {
            return null;
        }

        ResponseReasoningEffortLevel? effortLevel = reasoning.Effort switch
        {
            ReasoningEffort.None => ResponseReasoningEffortLevel.None,
            ReasoningEffort.Low => ResponseReasoningEffortLevel.Low,
            ReasoningEffort.Medium => ResponseReasoningEffortLevel.Medium,
            ReasoningEffort.High => ResponseReasoningEffortLevel.High,
            ReasoningEffort.ExtraHigh => new ResponseReasoningEffortLevel("xhigh"),
            _ => (ResponseReasoningEffortLevel?)null,
        };

        ResponseReasoningSummaryVerbosity? summary = reasoning.Output switch
        {
            ReasoningOutput.Summary => ResponseReasoningSummaryVerbosity.Concise,
            ReasoningOutput.Full => ResponseReasoningSummaryVerbosity.Detailed,
            _ => (ResponseReasoningSummaryVerbosity?)null, // None or null - let OpenAI use its default
        };

        if (effortLevel is null && summary is null)
        {
            return null;
        }

        return new ResponseReasoningOptions
        {
            ReasoningEffortLevel = effortLevel,
            ReasoningSummaryVerbosity = summary,
        };
    }

    /// <summary>Convert a sequence of <see cref="ChatMessage"/>s to <see cref="ResponseItem"/>s.</summary>
    internal static IEnumerable<ResponseItem> ToOpenAIResponseItems(IEnumerable<ChatMessage> inputs, ChatOptions? options)
    {
        _ = options; // currently unused

        Dictionary<string, McpServerToolCallContent>? idToContentMapping = null;

        foreach (ChatMessage input in inputs)
        {
            if (input.Role == ChatRole.System ||
                input.Role == OpenAIClientExtensions.ChatRoleDeveloper)
            {
                string text = input.Text;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return input.Role == ChatRole.System ?
                        ResponseItem.CreateSystemMessageItem(text) :
                        ResponseItem.CreateDeveloperMessageItem(text);
                }

                continue;
            }

            if (input.Role == ChatRole.User)
            {
                // Some AIContent items may map to ResponseItems directly. Others map to ResponseContentParts that need to be grouped together.
                // In order to preserve ordering, we yield ResponseItems as we find them, grouping ResponseContentParts between those yielded
                // items together into their own yielded item.

                List<ResponseContentPart>? parts = null;
                bool responseItemYielded = false;

                foreach (AIContent item in input.Contents)
                {
                    // Items that directly map to a ResponseItem.
                    ResponseItem? directItem = item switch
                    {
                        { RawRepresentation: ResponseItem rawRep } => rawRep,
                        ToolApprovalResponseContent { ToolCall: McpServerToolCallContent } toolResp => ResponseItem.CreateMcpApprovalResponseItem(toolResp.RequestId, toolResp.Approved),
                        _ => null
                    };

                    if (directItem is not null)
                    {
                        // Yield any parts already accumulated.
                        if (parts is not null)
                        {
                            yield return ResponseItem.CreateUserMessageItem(parts);
                            parts = null;
                        }

                        // Now yield the directly mapped item.
                        yield return directItem;

                        responseItemYielded = true;
                        continue;
                    }

                    // Items that map into ResponseContentParts and are grouped.
                    switch (item)
                    {
                        case AIContent when item.RawRepresentation is ResponseContentPart rawRep:
                            (parts ??= []).Add(rawRep);
                            break;

                        case TextContent textContent:
                            (parts ??= []).Add(ResponseContentPart.CreateInputTextPart(textContent.Text));
                            break;

                        case UriContent uriContent when uriContent.HasTopLevelMediaType("image"):
                            (parts ??= []).Add(ResponseContentPart.CreateInputImagePart(uriContent.Uri, GetImageDetail(item)));
                            break;

                        case UriContent uriContent when uriContent.MediaType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase):
                            (parts ??= []).Add(ResponseContentPart.CreateInputFilePart(uriContent.Uri));
                            break;

                        case DataContent dataContent when dataContent.HasTopLevelMediaType("image"):
                            (parts ??= []).Add(ResponseContentPart.CreateInputImagePart(BinaryData.FromBytes(dataContent.Data, dataContent.MediaType), GetImageDetail(item)));
                            break;

                        case DataContent dataContent when dataContent.MediaType.StartsWith("application/pdf", StringComparison.OrdinalIgnoreCase):
                            (parts ??= []).Add(ResponseContentPart.CreateInputFilePart(BinaryData.FromBytes(dataContent.Data, dataContent.MediaType), dataContent.MediaType, dataContent.Name ?? $"{Guid.NewGuid():N}.pdf"));
                            break;

                        case HostedFileContent fileContent when fileContent.HasTopLevelMediaType("image"):
                            (parts ??= []).Add(ResponseContentPart.CreateInputImagePart(fileContent.FileId, GetImageDetail(item)));
                            break;

                        case HostedFileContent fileContent:
                            (parts ??= []).Add(ResponseContentPart.CreateInputFilePart(fileContent.FileId));
                            break;

                        case ErrorContent errorContent when errorContent.ErrorCode == nameof(ResponseContentPartKind.Refusal):
                            (parts ??= []).Add(ResponseContentPart.CreateRefusalPart(errorContent.Message));
                            break;
                    }
                }

                // If we haven't accumulated any parts nor have we yielded any items, manufacture an empty input text part
                // to guarantee that every user message results in at least one ResponseItem.
                if (parts is null && !responseItemYielded)
                {
                    parts = [];
                    parts.Add(ResponseContentPart.CreateInputTextPart(string.Empty));
                    responseItemYielded = true;
                }

                // Final yield of any accumulated parts.
                if (parts is not null)
                {
                    yield return ResponseItem.CreateUserMessageItem(parts);
                    parts = null;
                }

                continue;
            }

            if (input.Role == ChatRole.Tool)
            {
                foreach (AIContent item in input.Contents)
                {
                    switch (item)
                    {
                        case AIContent when item.RawRepresentation is ResponseItem rawRep:
                            yield return rawRep;
                            break;

                        case ToolApprovalResponseContent toolResp when toolResp.ToolCall is McpServerToolCallContent:
                            yield return ResponseItem.CreateMcpApprovalResponseItem(toolResp.RequestId, toolResp.Approved);
                            break;

                        case FunctionResultContent resultContent:
                            static FunctionCallOutputResponseItem SerializeAIContent(string callId, IEnumerable<AIContent> contents)
                            {
                                List<FunctionToolCallOutputElement> elements = [];

                                foreach (var content in contents)
                                {
                                    switch (content)
                                    {
                                        case TextContent tc:
                                            elements.Add(new()
                                            {
                                                Type = "input_text",
                                                Text = tc.Text
                                            });
                                            break;

                                        case DataContent dc when dc.HasTopLevelMediaType("image"):
                                            elements.Add(new()
                                            {
                                                Type = "input_image",
                                                ImageUrl = dc.Uri
                                            });
                                            break;

                                        case DataContent dc:
                                            elements.Add(new()
                                            {
                                                Type = "input_file",
                                                FileData = dc.Uri, // contrary to the docs, file_data is expected to be a data URI, not just the base64 portion
                                                FileName = dc.Name ?? $"file_{Guid.NewGuid():N}", // contrary to the docs, file_name is required
                                            });
                                            break;

                                        case UriContent uc when uc.HasTopLevelMediaType("image"):
                                            elements.Add(new()
                                            {
                                                Type = "input_image",
                                                ImageUrl = uc.Uri.AbsoluteUri,
                                            });
                                            break;

                                        case UriContent uc:
                                            elements.Add(new()
                                            {
                                                Type = "input_file",
                                                FileUrl = uc.Uri.AbsoluteUri,
                                            });
                                            break;

                                        case HostedFileContent fc:
                                            elements.Add(new()
                                            {
                                                Type = fc.HasTopLevelMediaType("image") ? "input_image" : "input_file",
                                                FileId = fc.FileId,
                                                FileName = fc.Name,
                                            });
                                            break;

                                        default:
                                            // Fallback to serializing and storing the resulting JSON as text.
                                            try
                                            {
                                                elements.Add(new()
                                                {
                                                    Type = "input_text",
                                                    Text = JsonSerializer.Serialize(content, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(object))),
                                                });
                                            }
                                            catch (NotSupportedException)
                                            {
                                                // If the type can't be serialized, skip it.
                                            }
                                            break;
                                    }
                                }

                                FunctionCallOutputResponseItem outputItem = new(callId, string.Empty);
                                if (elements.Count > 0)
                                {
                                    outputItem.Patch.Set("$.output"u8, JsonSerializer.SerializeToUtf8Bytes(elements, OpenAIJsonContext.Default.ListFunctionToolCallOutputElement).AsSpan());
                                }

                                return outputItem;
                            }

                            switch (resultContent.Result)
                            {
                                case AIContent ac:
                                    yield return SerializeAIContent(resultContent.CallId, [ac]);
                                    break;

                                case IEnumerable<AIContent> items:
                                    yield return SerializeAIContent(resultContent.CallId, items);
                                    break;

                                default:
                                    string? result = resultContent.Result as string;
                                    if (result is null && resultContent.Result is { } resultObj)
                                    {
                                        try
                                        {
                                            result = JsonSerializer.Serialize(resultContent.Result, AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(object)));
                                        }
                                        catch (NotSupportedException)
                                        {
                                            // If the type can't be serialized, skip it.
                                        }
                                    }

                                    yield return ResponseItem.CreateFunctionCallOutputItem(resultContent.CallId, result ?? string.Empty);
                                    break;
                            }
                            break;
                    }
                }

                continue;
            }

            if (input.Role == ChatRole.Assistant)
            {
                foreach (AIContent item in input.Contents)
                {
                    switch (item)
                    {
                        case AIContent when item.RawRepresentation is ResponseItem rawRep:
                            yield return rawRep;
                            break;

                        case TextContent textContent:
                            yield return ResponseItem.CreateAssistantMessageItem(textContent.Text);
                            break;

                        case TextReasoningContent reasoningContent:
                            ReasoningResponseItem reasoningResponseItem = new(reasoningContent.Text)
                            {
                                EncryptedContent = reasoningContent.ProtectedData,
                            };

                            // Restore the reasoning item's id (stashed in AdditionalProperties on the way in)
                            // so that encrypted reasoning roundtrips in stateless (store=false) scenarios,
                            // where the service rejects a reasoning item that is missing its id. The value may
                            // be a string (in-process) or a JsonElement (after the history has been serialized
                            // and rehydrated, e.g. a persisted human-in-the-loop approval session).
                            if (reasoningContent.AdditionalProperties?.TryGetValue(ResponsesResponseMapper.ReasoningItemIdKey, out object? reasoningItemIdValue) is true)
                            {
                                string? reasoningItemId =
                                    reasoningItemIdValue as string ??
                                    (reasoningItemIdValue is JsonElement { ValueKind: JsonValueKind.String } jsonElement ? jsonElement.GetString() : null);

                                if (!string.IsNullOrEmpty(reasoningItemId))
                                {
                                    reasoningResponseItem.Id = reasoningItemId;
                                }
                            }

                            yield return reasoningResponseItem;
                            break;

                        case McpServerToolCallContent mstcc:
                            (idToContentMapping ??= [])[mstcc.CallId] = mstcc;
                            break;

                        case FunctionCallContent callContent:
                            yield return ResponseItem.CreateFunctionCallItem(
                                callContent.CallId,
                                callContent.Name,
                                BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
                                    callContent.Arguments,
                                    AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))));
                            break;

                        case ToolApprovalRequestContent toolReq when toolReq.ToolCall is McpServerToolCallContent mcpToolCall:
                            yield return ResponseItem.CreateMcpApprovalRequestItem(
                                toolReq.RequestId,
                                mcpToolCall.ServerName,
                                mcpToolCall.Name,
                                BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
                                    mcpToolCall.Arguments!,
                                    AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))));
                            break;

                        case McpServerToolResultContent mstrc:
                            if (idToContentMapping?.TryGetValue(mstrc.CallId, out McpServerToolCallContent? associatedCall) is true)
                            {
                                _ = idToContentMapping.Remove(mstrc.CallId);
                                McpToolCallItem mtci = ResponseItem.CreateMcpToolCallItem(
                                    associatedCall.ServerName,
                                    associatedCall.Name,
                                    BinaryData.FromBytes(JsonSerializer.SerializeToUtf8Bytes(
                                        associatedCall.Arguments!,
                                        AIJsonUtilities.DefaultOptions.GetTypeInfo(typeof(IDictionary<string, object?>)))));
                                if (mstrc.Outputs?.OfType<ErrorContent>().FirstOrDefault() is ErrorContent errorContent)
                                {
                                    mtci.Error = BinaryData.FromString(errorContent.Message);
                                }
                                else
                                {
                                    mtci.ToolOutput = string.Concat(mstrc.Outputs?.OfType<TextContent>() ?? []);
                                }

                                yield return mtci;
                            }

                            break;
                    }
                }
            }
        }
    }

    /// <summary>Adds all of the tool names from <paramref name="toolNames"/> to <paramref name="filter"/>.</summary>
    private static void AddAllMcpFilters(IList<string> toolNames, McpToolFilter filter)
    {
        foreach (var toolName in toolNames)
        {
            filter.ToolNames.Add(toolName);
        }
    }

    private static ResponseImageDetailLevel? GetImageDetail(AIContent content)
    {
        if (content.AdditionalProperties?.TryGetValue("detail", out object? value) is true)
        {
            return value switch
            {
                string detailString => new ResponseImageDetailLevel(detailString),
                ResponseImageDetailLevel detail => detail,

                // The SDK defines nullable and non-nullable op_Implicit conversions from string. Force a nullable result so
                // null does not bind to the non-nullable conversion, which throws ArgumentNullException.
                _ => (ResponseImageDetailLevel?)null
            };
        }

        return null;
    }

    /// <summary>Provides an <see cref="AITool"/> wrapper for a <see cref="ResponseTool"/>.</summary>
    internal sealed class ResponseToolAITool(ResponseTool tool) : AITool
    {
        public ResponseTool Tool => tool;
        public override string Name => Tool.GetType().Name;

        /// <inheritdoc />
        public override object? GetService(Type serviceType, object? serviceKey = null)
        {
            ArgumentNullException.ThrowIfNull(serviceType);

            return
                serviceKey is null && serviceType.IsInstanceOfType(Tool) ? Tool :
                base.GetService(serviceType, serviceKey);
        }
    }
}

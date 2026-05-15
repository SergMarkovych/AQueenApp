using System.Text.Json;
using Anthropic.SDK;
using Anthropic.SDK.Common;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;

// Aliases — keep AQueen.Types.Gateway.{Message, ContentBlock, CacheControl} as the
// short names in this file. SDK equivalents land under Sdk* names.
using SdkCacheControl = Anthropic.SDK.Messaging.CacheControl;
using SdkCacheControlType = Anthropic.SDK.Messaging.CacheControlType;
using SdkContentBase = Anthropic.SDK.Messaging.ContentBase;
using SdkMessage = Anthropic.SDK.Messaging.Message;
using SdkMessageParameters = Anthropic.SDK.Messaging.MessageParameters;
using SdkRoleType = Anthropic.SDK.Messaging.RoleType;
using SdkSystemMessage = Anthropic.SDK.Messaging.SystemMessage;
using SdkTextContent = Anthropic.SDK.Messaging.TextContent;
using SdkTool = Anthropic.SDK.Common.Tool;
using SdkToolChoice = Anthropic.SDK.Messaging.ToolChoice;
using SdkToolChoiceType = Anthropic.SDK.Messaging.ToolChoiceType;
using SdkToolResultContent = Anthropic.SDK.Messaging.ToolResultContent;
using SdkToolUseContent = Anthropic.SDK.Messaging.ToolUseContent;

namespace AQueen.App.Engine.ModelGateway;

// Concrete IAnthropicMessagesClient. Translates AQueen ModelRequest into the
// SDK's MessageParameters, invokes AnthropicClient.Messages.GetClaudeMessageAsync,
// translates the response back into AQueen types. The ONLY class in the
// codebase that names Anthropic.SDK types — enforced by AnthropicIsolationTests.
internal sealed class AnthropicMessagesClient : IAnthropicMessagesClient
{
    public async Task<AnthropicCallResult> CallAsync(
        ModelRequest request,
        string modelId,
        string apiKey,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var client = new AnthropicClient(new APIAuthentication(apiKey));

        var parameters = new SdkMessageParameters
        {
            Model     = modelId,
            MaxTokens = request.MaxOutputTokens,
            System    = MapSystemPrompt(request.SystemPrompt),
            Messages  = MapMessages(request.Messages),
        };
        if (request.Temperature is not null)
        {
            parameters.Temperature = (decimal)request.Temperature.Value;
        }
        if (request.StopSequences.Count > 0)
        {
            parameters.StopSequences = [.. request.StopSequences];
        }
        if (request.Tools.Count > 0)
        {
            parameters.Tools = MapTools(request.Tools);
            if (request.ToolChoice == ToolChoice.Required)
            {
                parameters.ToolChoice = new SdkToolChoice { Type = SdkToolChoiceType.Any };
            }
        }

        var response = await client.Messages.GetClaudeMessageAsync(parameters, ct).ConfigureAwait(false);

        return new AnthropicCallResult(
            Content:             MapResponseContent(response.Content),
            StopReason:          MapStopReason(response.StopReason),
            InputTokens:         response.Usage.InputTokens,
            OutputTokens:        response.Usage.OutputTokens,
            CacheReadTokens:     response.Usage.CacheReadInputTokens,
            CacheCreationTokens: response.Usage.CacheCreationInputTokens);
    }

    private static List<SdkSystemMessage> MapSystemPrompt(IReadOnlyList<SystemPromptPart> parts)
    {
        var list = new List<SdkSystemMessage>(parts.Count);
        foreach (var part in parts)
        {
            var cacheControl = part.CacheControl is not null
                ? new SdkCacheControl { Type = SdkCacheControlType.ephemeral }
                : null;
            list.Add(new SdkSystemMessage(part.Text, cacheControl!));
        }
        return list;
    }

    private static List<SdkMessage> MapMessages(IReadOnlyList<Message> messages)
    {
        var list = new List<SdkMessage>(messages.Count);
        foreach (var msg in messages)
        {
            var sdkRole = msg.Role == MessageRole.User ? SdkRoleType.User : SdkRoleType.Assistant;
            var content = new List<SdkContentBase>(msg.Content.Count);
            foreach (var block in msg.Content)
            {
                switch (block)
                {
                    case TextBlock t:
                        var text = new SdkTextContent { Text = t.Text };
                        if (t.CacheControl is not null)
                        {
                            text.CacheControl = new SdkCacheControl { Type = SdkCacheControlType.ephemeral };
                        }
                        content.Add(text);
                        break;
                    case ToolUseBlock u:
                        content.Add(new SdkToolUseContent
                        {
                            Id    = u.ToolCallId,
                            Name  = u.Name,
                            Input = JsonSerializer.SerializeToNode(u.Input)!,
                        });
                        break;
                    case ToolResultBlock r:
                        content.Add(new SdkToolResultContent
                        {
                            ToolUseId = r.ToolCallId,
                            Content   = [new SdkTextContent { Text = r.Output.GetRawText() }],
                            IsError   = r.IsError,
                        });
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown ContentBlock {block.GetType().Name}.");
                }
            }
            list.Add(new SdkMessage { Role = sdkRole, Content = content });
        }
        return list;
    }

    private static List<SdkTool> MapTools(IReadOnlyList<ToolDefinition> tools)
    {
        var list = new List<SdkTool>(tools.Count);
        foreach (var t in tools)
        {
            var sdkTool = new SdkTool(new Function(
                t.Name,
                t.Description,
                JsonSerializer.SerializeToNode(t.InputSchema)));
            if (t.CacheControl is not null)
            {
                sdkTool.Function.CacheControl = new SdkCacheControl { Type = SdkCacheControlType.ephemeral };
            }
            list.Add(sdkTool);
        }
        return list;
    }

    private static List<ContentBlock> MapResponseContent(List<SdkContentBase> blocks)
    {
        var list = new List<ContentBlock>(blocks.Count);
        foreach (var block in blocks)
        {
            switch (block)
            {
                case SdkTextContent t:
                    list.Add(new TextBlock(t.Text));
                    break;
                case SdkToolUseContent u:
                    list.Add(new ToolUseBlock(
                        ToolCallId: u.Id,
                        Name:       u.Name,
                        Input:      JsonSerializer.SerializeToElement(u.Input)));
                    break;
                default:
                    // Other block kinds (thinking, redacted_thinking, server_tool_use, etc.)
                    // are not v1 surface; collapse to a TextBlock holding the raw JSON for
                    // debugging instead of failing the run.
                    list.Add(new TextBlock(JsonSerializer.Serialize(block)));
                    break;
            }
        }
        return list;
    }

    private static StopReason MapStopReason(string? sdkReason) => sdkReason switch
    {
        "end_turn"      => StopReason.EndTurn,
        "tool_use"      => StopReason.ToolUse,
        "max_tokens"    => StopReason.MaxTokens,
        "stop_sequence" => StopReason.StopSequence,
        _               => StopReason.ModelError,
    };
}

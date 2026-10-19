using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AQueen.Types;
using AQueen.Types.Configurations;
using AQueen.Types.Enums;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;
using Microsoft.Extensions.Options;

namespace AQueen.App.Engine.ModelGateway;

// Optional model provider — local Ollama (http://localhost:11434/api/chat).
// Selected when ModelGateway:Provider = "ollama" in configuration.
// See docs/adr/0007-ollama-as-optional-provider.md.
//
// Pricing-table-bypass: every call is recorded as cost = $0.000000.
// modelProfileRef on the contract is ignored; OllamaSettings.Model is
// authoritative for Ollama runs.
public sealed class OllamaModelGateway : IModelGateway
{
    internal const string HttpClientName = "ollama";

    private static readonly JsonSerializerOptions OllamaJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IModelCallAuditor _auditor;
    private readonly IModelBodyCapturer _bodyCapturer;
    private readonly OllamaSettings _settings;
    private readonly TimeProvider _clock;
    private readonly Random _jitter;

    public OllamaModelGateway(
        IHttpClientFactory httpFactory,
        IOptions<OllamaSettings> settings,
        IModelCallAuditor auditor,
        IModelBodyCapturer bodyCapturer)
        : this(httpFactory, settings.Value, auditor, bodyCapturer, TimeProvider.System, Random.Shared)
    {
    }

    internal OllamaModelGateway(
        IHttpClientFactory httpFactory,
        OllamaSettings settings,
        IModelCallAuditor auditor,
        IModelBodyCapturer bodyCapturer,
        TimeProvider clock,
        Random jitter)
    {
        ArgumentNullException.ThrowIfNull(httpFactory);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(auditor);
        ArgumentNullException.ThrowIfNull(bodyCapturer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(jitter);
        _httpFactory = httpFactory;
        _settings = settings;
        _auditor = auditor;
        _bodyCapturer = bodyCapturer;
        _clock = clock;
        _jitter = jitter;
    }

    public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var requestHash = HashJson(request);
        var totalStart = _clock.GetUtcNow();

        for (var attempt = 1; attempt <= RetryPolicy.MaxAttempts; attempt++)
        {
            var attemptStart = _clock.GetUtcNow();
            var callId = Ulid.New();
            string? host = null;

            try
            {
                using var client = _httpFactory.CreateClient(HttpClientName);
                host = ModelProviders.HostOf(client.BaseAddress);
                var ollamaRequest = BuildOllamaRequest(request);
                var requestJson = JsonSerializer.Serialize(ollamaRequest, OllamaJson);
                using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");
                using var httpResponse = await client
                    .PostAsync(new Uri("api/chat", UriKind.Relative), requestContent, ct)
                    .ConfigureAwait(false);
                httpResponse.EnsureSuccessStatusCode();
                var responseJson = await httpResponse.Content
                    .ReadAsStringAsync(ct)
                    .ConfigureAwait(false);
                var ollamaResponse = JsonSerializer.Deserialize<OllamaChatResponse>(responseJson, OllamaJson)
                    ?? throw new InvalidOperationException("Ollama returned an empty response body.");

                await _bodyCapturer.WriteAsync(
                    request.RunId, callId, attempt, requestJson, responseJson, ct)
                    .ConfigureAwait(false);

                var attemptEnd = _clock.GetUtcNow();
                var content = MapResponseContent(ollamaResponse.Message);
                var stopReason = MapStopReason(ollamaResponse.DoneReason, content);

                var usage = new ModelUsage(
                    InputTokens: ollamaResponse.PromptEvalCount,
                    OutputTokens: ollamaResponse.EvalCount,
                    CacheReadTokens: 0,
                    CacheCreationTokens: 0,
                    Cost: new Money("USD", "0.000000"));

                var response = new ModelResponse(
                    CallId: callId,
                    ModelId: string.IsNullOrEmpty(ollamaResponse.Model) ? _settings.Model : ollamaResponse.Model,
                    Content: content,
                    StopReason: stopReason,
                    Usage: usage,
                    Attempt: attempt,
                    DurationMs: (int)(attemptEnd - attemptStart).TotalMilliseconds,
                    TotalDurationMs: (int)(attemptEnd - totalStart).TotalMilliseconds);

                await _auditor.WriteAsync(BuildAuditRow(
                    request, callId, response.ModelId, attempt, attemptStart, attemptEnd,
                    usage, stopReason.ToString(),
                    outcome: "success",
                    errorClass: null,
                    requestHash: requestHash,
                    responseHash: HashJson(response),
                    host: host), ct).ConfigureAwait(false);

                return response;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && RetryPolicy.IsTransient(ex)
                                       && attempt < RetryPolicy.MaxAttempts)
            {
                await _auditor.WriteAsync(BuildAuditRow(
                    request, callId, _settings.Model, attempt, attemptStart, _clock.GetUtcNow(),
                    usage: null,
                    stopReason: "model_error",
                    outcome: "retried",
                    errorClass: ex.GetType().Name,
                    requestHash: requestHash,
                    responseHash: null,
                    host: host), ct).ConfigureAwait(false);
                await Task.Delay(RetryPolicy.ComputeBackoff(attempt, _jitter), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _auditor.WriteAsync(BuildAuditRow(
                    request, callId, _settings.Model, attempt, attemptStart, _clock.GetUtcNow(),
                    usage: null,
                    stopReason: "model_error",
                    outcome: "failed",
                    errorClass: ex.GetType().Name,
                    requestHash: requestHash,
                    responseHash: null,
                    host: host), ct).ConfigureAwait(false);
                throw;
            }
        }

        throw new InvalidOperationException("RetryPolicy.MaxAttempts exhausted without throwing — unreachable.");
    }

    private OllamaChatRequest BuildOllamaRequest(ModelRequest request)
    {
        var messages = new List<OllamaMessage>();

        if (request.SystemPrompt.Count > 0)
        {
            messages.Add(new OllamaMessage
            {
                Role = "system",
                Content = string.Join("\n\n", request.SystemPrompt.Select(p => p.Text)),
            });
        }

        foreach (var aqMessage in request.Messages)
        {
            switch (aqMessage.Role)
            {
                case MessageRole.User:
                    AddUserContentBlocks(messages, aqMessage.Content);
                    break;
                case MessageRole.Assistant:
                    messages.Add(BuildAssistantMessage(aqMessage.Content));
                    break;
                default:
                    throw new InvalidOperationException($"Unknown MessageRole {aqMessage.Role}.");
            }
        }

        var tools = request.Tools.Count == 0 ? null : request.Tools
            .Select(t => new OllamaTool
            {
                Type = "function",
                Function = new OllamaToolFunction
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = t.InputSchema,
                },
            })
            .ToList();

        return new OllamaChatRequest
        {
            Model = _settings.Model,
            Messages = messages,
            Tools = tools,
            Stream = false,
            // Ollama's chat API accepts "auto" | "required" | "none" or a
            // {type:"function", function:{name}} object. v1 only needs Required.
            ToolChoice = request.ToolChoice == ToolChoice.Required && tools is { Count: > 0 } ? "required" : null,
            Options = new OllamaOptions
            {
                Temperature = request.Temperature.HasValue ? (double)request.Temperature.Value : null,
                NumPredict = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : null,
                Stop = request.StopSequences.Count == 0 ? null : request.StopSequences.ToList(),
            },
        };
    }

    private static void AddUserContentBlocks(List<OllamaMessage> messages, IReadOnlyList<ContentBlock> blocks)
    {
        // Tool results become {role:"tool"} messages; remaining text becomes a {role:"user"}.
        // This matches Ollama's expected alternation after an assistant tool_call turn.
        var pendingText = new List<string>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ToolResultBlock toolResult:
                    if (pendingText.Count > 0)
                    {
                        messages.Add(new OllamaMessage { Role = "user", Content = string.Join("\n", pendingText) });
                        pendingText.Clear();
                    }
                    messages.Add(new OllamaMessage
                    {
                        Role = "tool",
                        Content = toolResult.Output.GetRawText(),
                    });
                    break;
                case TextBlock textBlock:
                    pendingText.Add(textBlock.Text);
                    break;
                default:
                    pendingText.Add(JsonSerializer.Serialize(block));
                    break;
            }
        }

        if (pendingText.Count > 0)
        {
            messages.Add(new OllamaMessage { Role = "user", Content = string.Join("\n", pendingText) });
        }
    }

    private static OllamaMessage BuildAssistantMessage(IReadOnlyList<ContentBlock> blocks)
    {
        var texts = blocks.OfType<TextBlock>().Select(t => t.Text).ToList();
        var toolUses = blocks.OfType<ToolUseBlock>().ToList();

        return new OllamaMessage
        {
            Role = "assistant",
            Content = texts.Count == 0 ? string.Empty : string.Join("\n", texts),
            ToolCalls = toolUses.Count == 0 ? null : toolUses
                .Select(u => new OllamaToolCall
                {
                    Function = new OllamaFunction { Name = u.Name, Arguments = u.Input },
                })
                .ToList(),
        };
    }

    internal static List<ContentBlock> MapResponseContent(OllamaMessage message)
    {
        var content = new List<ContentBlock>();
        if (message is null)
        {
            return content;
        }

        if (!string.IsNullOrEmpty(message.Content))
        {
            content.Add(new TextBlock(message.Content));
        }
        else if (!string.IsNullOrEmpty(message.Thinking))
        {
            // Thinking models leave content empty and put reasoning in `thinking`.
            // Surface it so the ledger isn't mysteriously silent.
            content.Add(new TextBlock("[reasoning] " + message.Thinking));
        }

        if (message.ToolCalls is not null)
        {
            foreach (var call in message.ToolCalls)
            {
                if (call.Function is null)
                {
                    continue;
                }

                content.Add(new ToolUseBlock(
                    ToolCallId: Ulid.New().Value,
                    Name: call.Function.Name ?? string.Empty,
                    Input: call.Function.Arguments));
            }
        }

        // Modelfile-quirk fallback: some Ollama models (notably qwen2.5-coder)
        // emit the function call as a JSON object inside `content` instead of
        // populating `tool_calls[]`. If we got a content text but no structured
        // tool call, look for {"name":..., "arguments":{...}} and synthesize one.
        if (!content.OfType<ToolUseBlock>().Any() && !string.IsNullOrEmpty(message.Content))
        {
            var synthesized = TryParseInlineToolCall(message.Content);
            if (synthesized is not null)
            {
                content.Add(synthesized);
            }
        }

        return content;
    }

    internal static ToolUseBlock TryParseInlineToolCall(string text)
    {
        var candidate = StripCodeFence(text.Trim());
        var open = candidate.IndexOf('{');
        var close = candidate.LastIndexOf('}');
        if (open < 0 || close <= open)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(candidate[open..(close + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            if (!root.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String)
            {
                return null;
            }
            var fnName = name.GetString();
            if (string.IsNullOrEmpty(fnName))
            {
                return null;
            }

            JsonElement args;
            if (root.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                args = a.Clone();
            }
            else if (root.TryGetProperty("parameters", out var p) && p.ValueKind == JsonValueKind.Object)
            {
                args = p.Clone();
            }
            else
            {
                args = JsonDocument.Parse("{}").RootElement.Clone();
            }

            return new ToolUseBlock(ToolCallId: Ulid.New().Value, Name: fnName, Input: args);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string StripCodeFence(string text)
    {
        if (!text.StartsWith("```", StringComparison.Ordinal))
        {
            return text;
        }
        var firstNewline = text.IndexOf('\n');
        var closeFence = text.LastIndexOf("```", StringComparison.Ordinal);
        if (firstNewline <= 0 || closeFence <= firstNewline)
        {
            return text;
        }
        return text[(firstNewline + 1)..closeFence].Trim();
    }

    private static StopReason MapStopReason(string doneReason, IReadOnlyList<ContentBlock> content)
    {
        if (content.OfType<ToolUseBlock>().Any())
        {
            return StopReason.ToolUse;
        }

        return doneReason switch
        {
            "stop" => StopReason.EndTurn,
            "length" => StopReason.MaxTokens,
            _ => StopReason.EndTurn,
        };
    }

    private static string HashJson<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, AQueenJson.Options);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    private static ModelCallAuditRow BuildAuditRow(
        ModelRequest request,
        Ulid callId,
        string modelId,
        int attempt,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt,
        ModelUsage usage,
        string stopReason,
        string outcome,
        string errorClass,
        string requestHash,
        string responseHash,
        string host)
        => new(
            CallId: callId,
            RunId: request.RunId,
            ContractId: request.ContractId,
            TaskId: request.TaskId,
            StepNumber: request.StepNumber,
            CallerActorId: request.CallerActorId,
            ModelId: modelId,
            Attempt: attempt,
            StartedAt: startedAt,
            FinishedAt: finishedAt,
            DurationMs: (int)(finishedAt - startedAt).TotalMilliseconds,
            InputTokens: usage?.InputTokens ?? 0,
            OutputTokens: usage?.OutputTokens ?? 0,
            CacheReadTokens: 0,
            CacheCreationTokens: 0,
            Cost: usage?.Cost ?? new Money("USD", "0.000000"),
            StopReason: stopReason,
            Outcome: outcome,
            ErrorClass: errorClass,
            RequestHash: requestHash,
            ResponseHash: responseHash,
            Provider: ModelProviders.Ollama,
            Host: host);

    // --- Internal wire types for Ollama /api/chat ---

    internal sealed class OllamaChatRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; }
        [JsonPropertyName("messages")] public List<OllamaMessage> Messages { get; set; }
        [JsonPropertyName("tools")] public List<OllamaTool> Tools { get; set; }
        [JsonPropertyName("tool_choice")] public string ToolChoice { get; set; }
        [JsonPropertyName("stream")] public bool Stream { get; set; }
        [JsonPropertyName("options")] public OllamaOptions Options { get; set; }
    }

    internal sealed class OllamaMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; }
        [JsonPropertyName("content")] public string Content { get; set; }
        // Thinking/reasoning models (qwen3-*, deepseek-r1, etc.) put chain-of-
        // thought here. Not echoed back in the conversation, but captured so a
        // model that says nothing visible while still producing tool_calls
        // doesn't look mysteriously silent in the ledger.
        [JsonPropertyName("thinking")] public string Thinking { get; set; }
        [JsonPropertyName("tool_calls")] public List<OllamaToolCall> ToolCalls { get; set; }
    }

    internal sealed class OllamaToolCall
    {
        [JsonPropertyName("function")] public OllamaFunction Function { get; set; }
    }

    internal sealed class OllamaFunction
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("arguments")] public JsonElement Arguments { get; set; }
    }

    internal sealed class OllamaTool
    {
        [JsonPropertyName("type")] public string Type { get; set; }
        [JsonPropertyName("function")] public OllamaToolFunction Function { get; set; }
    }

    internal sealed class OllamaToolFunction
    {
        [JsonPropertyName("name")] public string Name { get; set; }
        [JsonPropertyName("description")] public string Description { get; set; }
        [JsonPropertyName("parameters")] public JsonElement Parameters { get; set; }
    }

    internal sealed class OllamaOptions
    {
        [JsonPropertyName("temperature")] public double? Temperature { get; set; }
        [JsonPropertyName("num_predict")] public int? NumPredict { get; set; }
        [JsonPropertyName("stop")] public List<string> Stop { get; set; }
    }

    internal sealed class OllamaChatResponse
    {
        [JsonPropertyName("model")] public string Model { get; set; }
        [JsonPropertyName("message")] public OllamaMessage Message { get; set; }
        [JsonPropertyName("done")] public bool Done { get; set; }
        [JsonPropertyName("done_reason")] public string DoneReason { get; set; }
        [JsonPropertyName("prompt_eval_count")] public int PromptEvalCount { get; set; }
        [JsonPropertyName("eval_count")] public int EvalCount { get; set; }
    }
}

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

// Optional model provider — local llama.cpp via llama-server's OpenAI-compatible
// /v1/chat/completions endpoint. Selected when ModelGateway:Provider = "llamacpp"
// in configuration. See docs/adr/0008-llama-cpp-and-speculative-decoding-deferred.md.
//
// Speculative decoding (if configured) is a llama-server startup flag, not a
// per-request concern — this gateway just talks to whatever server is running.
//
// Pricing-table-bypass: cost is always $0.000000 for llama.cpp runs.
// modelProfileRef on the contract is ignored; the active model is whichever
// GGUF llama-server was launched with.
public sealed class LlamaCppModelGateway : IModelGateway
{
    internal const string HttpClientName = "llamacpp";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly IHttpClientFactory _httpFactory;
    private readonly IModelCallAuditor _auditor;
    private readonly IModelBodyCapturer _bodyCapturer;
    private readonly LlamaCppSettings _settings;
    private readonly TimeProvider _clock;
    private readonly Random _jitter;

    public LlamaCppModelGateway(
        IHttpClientFactory httpFactory,
        IOptions<LlamaCppSettings> settings,
        IModelCallAuditor auditor,
        IModelBodyCapturer bodyCapturer)
        : this(httpFactory, settings.Value, auditor, bodyCapturer, TimeProvider.System, Random.Shared)
    {
    }

    internal LlamaCppModelGateway(
        IHttpClientFactory httpFactory,
        LlamaCppSettings settings,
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
                var openAiRequest = BuildOpenAiRequest(request);
                var requestJson = JsonSerializer.Serialize(openAiRequest, Json);
                using var requestContent = new StringContent(requestJson, Encoding.UTF8, "application/json");
                using var httpResponse = await client
                    .PostAsync(new Uri("v1/chat/completions", UriKind.Relative), requestContent, ct)
                    .ConfigureAwait(false);
                httpResponse.EnsureSuccessStatusCode();
                var responseJson = await httpResponse.Content
                    .ReadAsStringAsync(ct)
                    .ConfigureAwait(false);
                var openAiResponse = JsonSerializer.Deserialize<OpenAiChatResponse>(responseJson, Json)
                    ?? throw new InvalidOperationException("llama-server returned an empty response body.");

                await _bodyCapturer.WriteAsync(
                    request.RunId, callId, attempt, requestJson, responseJson, ct)
                    .ConfigureAwait(false);

                var attemptEnd = _clock.GetUtcNow();
                var content = MapResponseContent(openAiResponse);
                var stopReason = MapStopReason(openAiResponse, content);
                var modelId = string.IsNullOrEmpty(openAiResponse.Model) ? _settings.ModelLabel : openAiResponse.Model;

                var usage = new ModelUsage(
                    InputTokens: openAiResponse.Usage?.PromptTokens ?? 0,
                    OutputTokens: openAiResponse.Usage?.CompletionTokens ?? 0,
                    CacheReadTokens: 0,
                    CacheCreationTokens: 0,
                    Cost: new Money("USD", "0.000000"));

                var response = new ModelResponse(
                    CallId: callId,
                    ModelId: modelId,
                    Content: content,
                    StopReason: stopReason,
                    Usage: usage,
                    Attempt: attempt,
                    DurationMs: (int)(attemptEnd - attemptStart).TotalMilliseconds,
                    TotalDurationMs: (int)(attemptEnd - totalStart).TotalMilliseconds);

                await _auditor.WriteAsync(BuildAuditRow(
                    request, callId, modelId, attempt, attemptStart, attemptEnd,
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
                    request, callId, _settings.ModelLabel, attempt, attemptStart, _clock.GetUtcNow(),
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
                    request, callId, _settings.ModelLabel, attempt, attemptStart, _clock.GetUtcNow(),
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

    private OpenAiChatRequest BuildOpenAiRequest(ModelRequest request)
    {
        var messages = new List<OpenAiMessage>();

        if (request.SystemPrompt.Count > 0)
        {
            messages.Add(new OpenAiMessage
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
            .Select(t => new OpenAiTool
            {
                Type = "function",
                Function = new OpenAiToolFunction
                {
                    Name = t.Name,
                    Description = t.Description,
                    Parameters = t.InputSchema,
                },
            })
            .ToList();

        return new OpenAiChatRequest
        {
            // llama-server ignores `model` (only one is loaded) but the OpenAI
            // client convention requires the field. Pass the label as a
            // courtesy so logs aren't blank.
            Model = _settings.ModelLabel,
            Messages = messages,
            Tools = tools,
            ToolChoice = request.ToolChoice == ToolChoice.Required && tools is { Count: > 0 } ? "required" : null,
            Temperature = request.Temperature.HasValue ? (double)request.Temperature.Value : null,
            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : null,
            Stop = request.StopSequences.Count == 0 ? null : request.StopSequences.ToList(),
            Stream = false,
        };
    }

    private static void AddUserContentBlocks(List<OpenAiMessage> messages, IReadOnlyList<ContentBlock> blocks)
    {
        // The OpenAI surface expects {role:"tool", tool_call_id:...} for tool
        // results, alternating with normal {role:"user"} messages.
        var pendingText = new List<string>();
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ToolResultBlock toolResult:
                    if (pendingText.Count > 0)
                    {
                        messages.Add(new OpenAiMessage { Role = "user", Content = string.Join("\n", pendingText) });
                        pendingText.Clear();
                    }
                    messages.Add(new OpenAiMessage
                    {
                        Role = "tool",
                        ToolCallId = toolResult.ToolCallId,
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
            messages.Add(new OpenAiMessage { Role = "user", Content = string.Join("\n", pendingText) });
        }
    }

    private static OpenAiMessage BuildAssistantMessage(IReadOnlyList<ContentBlock> blocks)
    {
        var texts = blocks.OfType<TextBlock>().Select(t => t.Text).ToList();
        var toolUses = blocks.OfType<ToolUseBlock>().ToList();

        return new OpenAiMessage
        {
            Role = "assistant",
            Content = texts.Count == 0 ? string.Empty : string.Join("\n", texts),
            ToolCalls = toolUses.Count == 0 ? null : toolUses
                .Select(u => new OpenAiToolCall
                {
                    Id = u.ToolCallId,
                    Type = "function",
                    Function = new OpenAiFunctionCall
                    {
                        Name = u.Name,
                        // OpenAI spec: arguments is a JSON-encoded STRING, not an object.
                        Arguments = u.Input.GetRawText(),
                    },
                })
                .ToList(),
        };
    }

    internal static List<ContentBlock> MapResponseContent(OpenAiChatResponse response)
    {
        var content = new List<ContentBlock>();
        if (response?.Choices is null || response.Choices.Count == 0)
        {
            return content;
        }
        var msg = response.Choices[0].Message;
        if (msg is null)
        {
            return content;
        }

        if (!string.IsNullOrEmpty(msg.Content))
        {
            content.Add(new TextBlock(msg.Content));
        }

        if (msg.ToolCalls is not null)
        {
            foreach (var call in msg.ToolCalls)
            {
                if (call.Function is null)
                {
                    continue;
                }
                JsonElement input;
                try
                {
                    // OpenAI's tool_calls[].function.arguments is a JSON-encoded
                    // STRING; parse back to the JsonElement AQueen expects.
                    input = string.IsNullOrEmpty(call.Function.Arguments)
                        ? EmptyObject()
                        : JsonDocument.Parse(call.Function.Arguments).RootElement.Clone();
                }
                catch (JsonException)
                {
                    input = EmptyObject();
                }
                content.Add(new ToolUseBlock(
                    ToolCallId: string.IsNullOrEmpty(call.Id) ? Ulid.New().Value : call.Id,
                    Name: call.Function.Name ?? string.Empty,
                    Input: input));
            }
        }

        // Fallback: some models (notably xLAM-2, qwen2.5-coder under llama.cpp)
        // emit the tool call inline in `content` rather than populating
        // `tool_calls[]`. Recognise three shapes:
        //   - `[{name, arguments}]`              — JSON array (xLAM-2)
        //   - `{name, arguments}`                — bare object (qwen-coder Ollama)
        //   - `{{name, arguments}}`              — double-braced (qwen-coder llama.cpp Jinja artefact)
        if (!content.OfType<ToolUseBlock>().Any() && !string.IsNullOrEmpty(msg.Content))
        {
            var synthesized = TryParseInlineToolCall(msg.Content);
            if (synthesized is not null)
            {
                content.Add(synthesized);
            }
        }

        return content;
    }

    internal static ToolUseBlock? TryParseInlineToolCall(string text)
    {
        var candidate = StripCodeFence(text.Trim());

        // Array shape: [{name:..., arguments:...}]
        var arrStart = candidate.IndexOf('[');
        var arrEnd = candidate.LastIndexOf(']');
        if (arrStart >= 0 && arrEnd > arrStart)
        {
            try
            {
                using var doc = JsonDocument.Parse(candidate[arrStart..(arrEnd + 1)]);
                if (doc.RootElement.ValueKind == JsonValueKind.Array
                    && doc.RootElement.GetArrayLength() > 0)
                {
                    var first = doc.RootElement[0];
                    var block = TryBuildFromObject(first);
                    if (block is not null)
                    {
                        return block;
                    }
                }
            }
            catch (JsonException) { }
        }

        // Object shape (possibly wrapped in extra braces).
        var objStart = candidate.IndexOf('{');
        var objEnd = candidate.LastIndexOf('}');
        if (objStart < 0 || objEnd <= objStart)
        {
            return null;
        }

        // Try parsing the substring as-is first; fall back to stripping one
        // level of outer braces (the qwen-coder llama.cpp Jinja artefact).
        var candidates = new List<string>(2) { candidate[objStart..(objEnd + 1)] };
        if (candidate.StartsWith("{{", StringComparison.Ordinal) && candidate.EndsWith("}}", StringComparison.Ordinal))
        {
            candidates.Add(candidate.Substring(1, candidate.Length - 2));
        }
        foreach (var c in candidates)
        {
            try
            {
                using var doc = JsonDocument.Parse(c);
                var block = TryBuildFromObject(doc.RootElement);
                if (block is not null)
                {
                    return block;
                }
            }
            catch (JsonException) { }
        }
        return null;
    }

    private static ToolUseBlock? TryBuildFromObject(JsonElement root)
    {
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
            args = EmptyObject();
        }

        return new ToolUseBlock(ToolCallId: Ulid.New().Value, Name: fnName, Input: args);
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

    private static StopReason MapStopReason(OpenAiChatResponse response, IReadOnlyList<ContentBlock> content)
    {
        if (content.OfType<ToolUseBlock>().Any())
        {
            return StopReason.ToolUse;
        }
        var finish = response?.Choices?.Count > 0 ? response.Choices[0].FinishReason : null;
        return finish switch
        {
            "stop"        => StopReason.EndTurn,
            "tool_calls"  => StopReason.ToolUse,
            "length"      => StopReason.MaxTokens,
            _             => StopReason.EndTurn,
        };
    }

    private static JsonElement EmptyObject()
        => JsonDocument.Parse("{}").RootElement.Clone();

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
        ModelUsage? usage,
        string stopReason,
        string outcome,
        string? errorClass,
        string requestHash,
        string? responseHash,
        string? host)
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
            Provider: ModelProviders.LlamaCpp,
            Host: host);

    // --- OpenAI-compat wire types -----------------------------------------

    internal sealed class OpenAiChatRequest
    {
        [JsonPropertyName("model")]        public string Model { get; set; } = string.Empty;
        [JsonPropertyName("messages")]     public List<OpenAiMessage> Messages { get; set; } = [];
        [JsonPropertyName("tools")]        public List<OpenAiTool>? Tools { get; set; }
        [JsonPropertyName("tool_choice")]  public string? ToolChoice { get; set; }
        [JsonPropertyName("temperature")]  public double? Temperature { get; set; }
        [JsonPropertyName("max_tokens")]   public int? MaxTokens { get; set; }
        [JsonPropertyName("stop")]         public List<string>? Stop { get; set; }
        [JsonPropertyName("stream")]       public bool Stream { get; set; }
    }

    internal sealed class OpenAiMessage
    {
        [JsonPropertyName("role")]          public string Role { get; set; } = string.Empty;
        [JsonPropertyName("content")]       public string? Content { get; set; }
        [JsonPropertyName("tool_call_id")]  public string? ToolCallId { get; set; }
        [JsonPropertyName("tool_calls")]    public List<OpenAiToolCall>? ToolCalls { get; set; }
    }

    internal sealed class OpenAiToolCall
    {
        [JsonPropertyName("id")]        public string? Id { get; set; }
        [JsonPropertyName("type")]      public string? Type { get; set; }
        [JsonPropertyName("function")]  public OpenAiFunctionCall? Function { get; set; }
    }

    internal sealed class OpenAiFunctionCall
    {
        [JsonPropertyName("name")]       public string? Name { get; set; }
        [JsonPropertyName("arguments")]  public string? Arguments { get; set; }
    }

    internal sealed class OpenAiTool
    {
        [JsonPropertyName("type")]      public string Type { get; set; } = "function";
        [JsonPropertyName("function")]  public OpenAiToolFunction Function { get; set; } = new();
    }

    internal sealed class OpenAiToolFunction
    {
        [JsonPropertyName("name")]         public string Name { get; set; } = string.Empty;
        [JsonPropertyName("description")]  public string Description { get; set; } = string.Empty;
        [JsonPropertyName("parameters")]   public JsonElement Parameters { get; set; }
    }

    internal sealed class OpenAiChatResponse
    {
        [JsonPropertyName("model")]    public string? Model { get; set; }
        [JsonPropertyName("choices")]  public List<OpenAiChoice>? Choices { get; set; }
        [JsonPropertyName("usage")]    public OpenAiUsage? Usage { get; set; }
    }

    internal sealed class OpenAiChoice
    {
        [JsonPropertyName("index")]          public int Index { get; set; }
        [JsonPropertyName("message")]        public OpenAiMessage? Message { get; set; }
        [JsonPropertyName("finish_reason")]  public string? FinishReason { get; set; }
    }

    internal sealed class OpenAiUsage
    {
        [JsonPropertyName("prompt_tokens")]      public int PromptTokens { get; set; }
        [JsonPropertyName("completion_tokens")]  public int CompletionTokens { get; set; }
        [JsonPropertyName("total_tokens")]       public int TotalTokens { get; set; }
    }
}

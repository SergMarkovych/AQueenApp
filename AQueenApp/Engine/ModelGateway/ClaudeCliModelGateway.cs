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

// Optional model provider — the local Claude Code CLI (claude.exe) driven under
// subscription auth (NO API key) as a single-completion model. Selected when
// ModelGateway:Provider = "claude-cli". See ADR-0013.
//
// The whole ModelRequest is flattened into one prompt (system + conversation +
// tool catalogue + a strict "emit one {name,arguments} JSON object" trailer);
// the CLI is invoked with --tools "" --max-turns 1 so it answers in a single
// turn rather than running its own agent loop. The envelope's `.result` text is
// the model's reply, from which TryParseInlineToolCall extracts the ToolUseBlock
// — the same fallback the Ollama/llama.cpp gateways use for content-embedded
// calls. A num_turns > 1 in the envelope means the single-call contract was
// violated (the agent looped), and is treated as a failed call.
//
// Cost comes straight from the envelope's total_cost_usd (subscription-billed,
// but the CLI still reports a notional cost), unlike the local-server providers
// which hardcode $0.000000.
public sealed class ClaudeCliModelGateway : IModelGateway
{
    private readonly IClaudeCliRunner _runner;
    private readonly IModelCallAuditor _auditor;
    private readonly IModelBodyCapturer _bodyCapturer;
    private readonly ClaudeCliSettings _settings;
    private readonly TimeProvider _clock;
    private readonly Random _jitter;

    public ClaudeCliModelGateway(
        IClaudeCliRunner runner,
        IOptions<ClaudeCliSettings> settings,
        IModelCallAuditor auditor,
        IModelBodyCapturer bodyCapturer)
        : this(runner, settings.Value, auditor, bodyCapturer, TimeProvider.System, Random.Shared)
    {
    }

    internal ClaudeCliModelGateway(
        IClaudeCliRunner runner,
        ClaudeCliSettings settings,
        IModelCallAuditor auditor,
        IModelBodyCapturer bodyCapturer,
        TimeProvider clock,
        Random jitter)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(auditor);
        ArgumentNullException.ThrowIfNull(bodyCapturer);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(jitter);
        _runner = runner;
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
        var correctToolUse = false;

        for (var attempt = 1; attempt <= RetryPolicy.MaxAttempts; attempt++)
        {
            var attemptStart = _clock.GetUtcNow();
            var callId = Ulid.New();

            try
            {
                var (systemPrompt, userPrompt) = BuildPrompt(request, correctToolUse);
                var envelopeJson = await _runner.RunAsync(systemPrompt, userPrompt, ct).ConfigureAwait(false);

                // Capture both channels so the audited request body matches what the
                // CLI actually received (system via --system-prompt-file, user via stdin).
                var capturedPrompt = string.IsNullOrEmpty(systemPrompt)
                    ? userPrompt
                    : $"# System prompt (--system-prompt-file)\n{systemPrompt}\n\n# User prompt (stdin)\n{userPrompt}";
                await _bodyCapturer.WriteAsync(
                    request.RunId, callId, attempt, capturedPrompt, envelopeJson, ct)
                    .ConfigureAwait(false);

                var envelope = ParseEnvelope(envelopeJson);

                var attemptEnd = _clock.GetUtcNow();
                var content = MapResponseContent(envelope);
                var stopReason = MapStopReason(envelope, content);
                var modelId = string.IsNullOrEmpty(envelope.ModelId) ? _settings.Model : envelope.ModelId;

                var usage = new ModelUsage(
                    InputTokens: envelope.Usage?.InputTokens ?? 0,
                    OutputTokens: envelope.Usage?.OutputTokens ?? 0,
                    CacheReadTokens: envelope.Usage?.CacheReadInputTokens ?? 0,
                    CacheCreationTokens: envelope.Usage?.CacheCreationInputTokens ?? 0,
                    Cost: new Money("USD", FormatCost(envelope.TotalCostUsd)));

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
                    responseHash: HashJson(response)), ct).ConfigureAwait(false);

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
                    responseHash: null), ct).ConfigureAwait(false);
                // Sticky: once the model has reached for a tool on this call, every later
                // retry keeps the notice, even if an unrelated timeout came in between.
                correctToolUse |= ex is ClaudeCliMaxTurnsException;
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
                    responseHash: null), ct).ConfigureAwait(false);
                throw;
            }
        }

        throw new InvalidOperationException("RetryPolicy.MaxAttempts exhausted without throwing — unreachable.");
    }

    // Splits the typed request into TWO prompts: the SYSTEM channel (persona,
    // tool catalogue, output contract) and the USER channel (conversation). The
    // split is load-bearing — the gateway framing ("you are X, emit ONLY JSON")
    // in a user message trips Claude Code's prompt-injection refusal; as a system
    // prompt it is honoured. The runner sends System via --system-prompt-file and
    // User via stdin. The CLI has no structured tool surface, so the catalogue and
    // an exacting output contract are baked into the system text; TryParseInlineToolCall
    // then recovers the structured call from the reply. See ADR-0013.
    internal static (string System, string User) BuildPrompt(ModelRequest request, bool correctToolUse = false)
    {
        // System channel: persona + tool catalogue + the JSON output contract.
        var sys = new StringBuilder();
        if (request.SystemPrompt.Count > 0)
        {
            sys.Append(string.Join("\n\n", request.SystemPrompt.Select(p => p.Text)));
        }

        if (request.Tools.Count > 0)
        {
            if (sys.Length > 0)
            {
                sys.Append("\n\n");
            }

            sys.Append("# Available tools\n");
            foreach (var tool in request.Tools)
            {
                sys.Append(tool.Name).Append(": ").Append(tool.Description).Append('\n');
                sys.Append("schema: ").Append(tool.InputSchema.GetRawText()).Append('\n');
            }

            var names = string.Join(", ", request.Tools.Select(t => t.Name));
            sys.Append("\n# Response format\n");
            // Forceful framing is load-bearing for claude-cli: the rules above
            // ("use list_files / edit_file …") prime Claude Code to ACT, so once the
            // conversation carries tool results it emits a real tool_use block and,
            // under --max-turns 1, dies with error_max_turns. Framing it as a tool-less
            // planning function that only NAMES the next action keeps it to one text turn.
            sys.Append("You are a planning function: you have NO tools and CANNOT act. ");
            sys.Append("You do NOT call list_files/read_file/edit_file/run_tests yourself — you only NAME ");
            sys.Append("the next action and the system performs it. NEVER emit a tool_use / function call. ");
            sys.Append("Respond with ONLY a single JSON object, as plain TEXT: {\"name\":\"<one of: ")
              .Append(names)
              .Append(">\",\"arguments\":{...}} whose arguments match that tool's schema. ");
            sys.Append("No prose, no markdown fences, no tool_use blocks — only the JSON text.");
        }

        // User channel: the conversation. Repo file content (tool results, prior
        // messages) is flattened verbatim here and is UNTRUSTED — a prompt-injection
        // boundary. The CLI runs key-free with --tools ""/--max-turns 1, so injected
        // instructions can't drive tool use; acceptable for controlled-repo experiments only.
        var user = new StringBuilder();
        user.Append("# Conversation\n");
        foreach (var message in request.Messages)
        {
            switch (message.Role)
            {
                case MessageRole.User:
                    RenderUserBlocks(user, message.Content);
                    break;
                case MessageRole.Assistant:
                    RenderAssistantBlocks(user, message.Content);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown MessageRole {message.Role}.");
            }
        }

        if (correctToolUse)
        {
            user.Append(ToolUseCorrectiveNotice);
        }

        return (sys.ToString(), user.ToString());
    }

    // A model that emitted tool_use for a conversation tends to repeat it on an
    // identical retry, so the retry after error_max_turns says so explicitly.
    internal const string ToolUseCorrectiveNotice =
        "\n# Notice\nYour previous reply attempted a tool call. Tools are unavailable. "
        + "Reply with ONLY the single JSON object, as plain text.\n";

    private static void RenderUserBlocks(StringBuilder sb, IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case ToolResultBlock toolResult:
                    sb.Append("TOOL RESULT (").Append(toolResult.ToolCallId).Append("): ")
                      .Append(toolResult.Output.GetRawText()).Append('\n');
                    break;
                case TextBlock textBlock:
                    sb.Append("USER: ").Append(textBlock.Text).Append('\n');
                    break;
                default:
                    sb.Append("USER: ").Append(JsonSerializer.Serialize(block)).Append('\n');
                    break;
            }
        }
    }

    private static void RenderAssistantBlocks(StringBuilder sb, IReadOnlyList<ContentBlock> blocks)
    {
        foreach (var block in blocks)
        {
            switch (block)
            {
                case TextBlock textBlock:
                    sb.Append("ASSISTANT: ").Append(textBlock.Text).Append('\n');
                    break;
                case ToolUseBlock toolUse:
                    sb.Append("ASSISTANT TOOL CALL (").Append(toolUse.ToolCallId).Append("): ")
                      .Append("{\"name\":\"").Append(toolUse.Name).Append("\",\"arguments\":")
                      .Append(toolUse.Input.GetRawText()).Append("}\n");
                    break;
                default:
                    sb.Append("ASSISTANT: ").Append(JsonSerializer.Serialize(block)).Append('\n');
                    break;
            }
        }
    }

    internal static ClaudeCliEnvelope ParseEnvelope(string envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson))
        {
            throw new InvalidOperationException("claude CLI returned an empty response.");
        }

        ClaudeCliEnvelope envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ClaudeCliEnvelope>(envelopeJson, CliJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("claude CLI returned a non-JSON envelope.", ex);
        }

        if (envelope is null)
        {
            throw new InvalidOperationException("claude CLI returned a null envelope.");
        }

        if (envelope.IsError)
        {
            throw new InvalidOperationException(
                $"claude CLI reported an error (subtype: {envelope.Subtype ?? "unknown"}).");
        }

        // Defense-in-depth against the --tools ""/--max-turns 1 single-call
        // contract failing: a num_turns > 1 means the CLI ran its agent loop and
        // possibly mutated state, so the result is NOT a single completion and
        // must not be trusted as one.
        if (envelope.NumTurns > 1)
        {
            throw new ClaudeCliMultiTurnException(
                $"claude CLI returned num_turns={envelope.NumTurns}; the single-call contract "
                + "(--tools \"\" --max-turns 1) was violated, so the result cannot be trusted as a "
                + "single completion. See ADR-0013.");
        }

        return envelope;
    }

    internal static List<ContentBlock> MapResponseContent(ClaudeCliEnvelope envelope)
    {
        var content = new List<ContentBlock>();
        var result = envelope?.Result;
        if (string.IsNullOrWhiteSpace(result))
        {
            return content;
        }

        var toolUse = TryParseInlineToolCall(result);
        if (toolUse is not null)
        {
            content.Add(toolUse);
        }
        else
        {
            content.Add(new TextBlock(result));
        }

        return content;
    }

    // Shape: {"name":"<tool>","arguments":{...}}, optionally wrapped in ```json
    // fences or preceded by prose. Same recovery the Ollama gateway performs on
    // content-embedded tool calls.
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

    private static StopReason MapStopReason(ClaudeCliEnvelope envelope, IReadOnlyList<ContentBlock> content)
    {
        if (content.OfType<ToolUseBlock>().Any())
        {
            return StopReason.ToolUse;
        }

        return envelope?.StopReason switch
        {
            "end_turn"      => StopReason.EndTurn,
            "max_tokens"    => StopReason.MaxTokens,
            "stop_sequence" => StopReason.StopSequence,
            _               => StopReason.EndTurn,
        };
    }

    // total_cost_usd is a JSON number; render it through Money's decimal-as-string
    // convention to avoid float drift across the ledger boundary.
    private static string FormatCost(decimal? costUsd)
        => (costUsd ?? 0m).ToString("F6", System.Globalization.CultureInfo.InvariantCulture);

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
        string responseHash)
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
            CacheReadTokens: usage?.CacheReadTokens ?? 0,
            CacheCreationTokens: usage?.CacheCreationTokens ?? 0,
            Cost: usage?.Cost ?? new Money("USD", "0.000000"),
            StopReason: stopReason,
            Outcome: outcome,
            ErrorClass: errorClass,
            RequestHash: requestHash,
            ResponseHash: responseHash,
            Provider: ModelProviders.ClaudeCli,
            Host: null);

    private static readonly JsonSerializerOptions CliJson = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    // --- claude --output-format json envelope ---

    internal sealed class ClaudeCliEnvelope
    {
        [JsonPropertyName("type")] public string Type { get; set; }
        [JsonPropertyName("subtype")] public string Subtype { get; set; }
        [JsonPropertyName("is_error")] public bool IsError { get; set; }
        [JsonPropertyName("num_turns")] public int NumTurns { get; set; }
        [JsonPropertyName("result")] public string Result { get; set; }
        [JsonPropertyName("stop_reason")] public string StopReason { get; set; }
        [JsonPropertyName("model")] public string ModelId { get; set; }
        [JsonPropertyName("total_cost_usd")] public decimal? TotalCostUsd { get; set; }
        [JsonPropertyName("usage")] public ClaudeCliUsage Usage { get; set; }
    }

    internal sealed class ClaudeCliUsage
    {
        [JsonPropertyName("input_tokens")] public int InputTokens { get; set; }
        [JsonPropertyName("output_tokens")] public int OutputTokens { get; set; }
        [JsonPropertyName("cache_creation_input_tokens")] public int CacheCreationInputTokens { get; set; }
        [JsonPropertyName("cache_read_input_tokens")] public int CacheReadInputTokens { get; set; }
    }
}

// Distinct error class for a single-call-contract violation: the CLI returned
// num_turns > 1, meaning it ran its agent loop despite --tools ""/--max-turns 1.
// Treated as a failed call (audited as ClaudeCliMultiTurnException). See ADR-0013.
public sealed class ClaudeCliMultiTurnException : Exception
{
    public ClaudeCliMultiTurnException(string message) : base(message)
    {
    }

    public ClaudeCliMultiTurnException(string message, Exception inner) : base(message, inner)
    {
    }
}

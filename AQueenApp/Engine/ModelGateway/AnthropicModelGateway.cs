using System.Security.Cryptography;
using System.Text.Json;
using AQueen.Types;
using AQueen.Types.Gateway;
using AQueen.Types.Ids;
using AQueen.Types.Ledger;
using AQueen.Types.Serialization;

namespace AQueen.App.Engine.ModelGateway;

// Concrete IModelGateway:
//   1. Loads the Anthropic API key from ISecretProvider (env-var at v1).
//   2. Resolves the AQueen modelProfileRef -> concrete model id + per-token prices.
//   3. Invokes IAnthropicMessagesClient with the typed request.
//   4. Retries on transient errors per docs/03-runtime-security.md §9.
//   5. Writes a ModelCallAuditRow per attempt (success / retried / failed).
//   6. Stamps the AQueen-owned CallId, ModelId, durations and computed cost
//      onto the returned ModelResponse.
public sealed class AnthropicModelGateway : IModelGateway
{
    private const string AnthropicKeyName = "ANTHROPIC_API_KEY";

    private readonly ISecretProvider _secrets;
    private readonly IAnthropicMessagesClient _client;
    private readonly ModelPricingTable _pricing;
    private readonly IModelCallAuditor _auditor;
    private readonly TimeProvider _clock;
    private readonly Random _jitter;

    public AnthropicModelGateway(
        ISecretProvider secrets,
        ModelPricingTable pricing,
        IModelCallAuditor auditor)
        : this(secrets, new AnthropicMessagesClient(), pricing, auditor, TimeProvider.System, Random.Shared)
    {
    }

    // Internal ctor — full DI surface for tests (fake IAnthropicMessagesClient,
    // FakeTimeProvider, deterministic Random).
    internal AnthropicModelGateway(
        ISecretProvider secrets,
        IAnthropicMessagesClient client,
        ModelPricingTable pricing,
        IModelCallAuditor auditor,
        TimeProvider clock,
        Random jitter)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(pricing);
        ArgumentNullException.ThrowIfNull(auditor);
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(jitter);
        _secrets  = secrets;
        _client   = client;
        _pricing  = pricing;
        _auditor  = auditor;
        _clock    = clock;
        _jitter   = jitter;
    }

    public async Task<ModelResponse> CallAsync(ModelRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var apiKey      = await _secrets.GetSecretAsync(AnthropicKeyName, ct).ConfigureAwait(false);
        var pricing     = _pricing.Resolve(request.ModelProfileRef);
        var requestHash = HashJson(request);
        var totalStart  = _clock.GetUtcNow();

        for (var attempt = 1; attempt <= RetryPolicy.MaxAttempts; attempt++)
        {
            var attemptStart = _clock.GetUtcNow();
            var callId       = Ulid.New();

            try
            {
                var sdkResult = await _client.CallAsync(request, pricing.ModelId, apiKey, ct).ConfigureAwait(false);
                var attemptEnd = _clock.GetUtcNow();

                var cost = _pricing.ComputeCost(
                    request.ModelProfileRef,
                    sdkResult.InputTokens,
                    sdkResult.OutputTokens,
                    sdkResult.CacheReadTokens,
                    sdkResult.CacheCreationTokens);

                var usage = new ModelUsage(
                    InputTokens:         sdkResult.InputTokens,
                    OutputTokens:        sdkResult.OutputTokens,
                    CacheReadTokens:     sdkResult.CacheReadTokens,
                    CacheCreationTokens: sdkResult.CacheCreationTokens,
                    Cost:                cost);

                var response = new ModelResponse(
                    CallId:          callId,
                    ModelId:         pricing.ModelId,
                    Content:         sdkResult.Content,
                    StopReason:      sdkResult.StopReason,
                    Usage:           usage,
                    Attempt:         attempt,
                    DurationMs:      (int)(attemptEnd - attemptStart).TotalMilliseconds,
                    TotalDurationMs: (int)(attemptEnd - totalStart).TotalMilliseconds);

                var responseHash = HashJson(response);

                await _auditor.WriteAsync(AuditRow(
                    request, callId, pricing.ModelId, attempt,
                    attemptStart, attemptEnd,
                    sdkResult.InputTokens, sdkResult.OutputTokens,
                    sdkResult.CacheReadTokens, sdkResult.CacheCreationTokens,
                    cost,
                    stopReason:   sdkResult.StopReason.ToString(),
                    outcome:      "success",
                    errorClass:   null,
                    requestHash:  requestHash,
                    responseHash: responseHash),
                    ct).ConfigureAwait(false);

                return response;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                                       && RetryPolicy.IsTransient(ex)
                                       && attempt < RetryPolicy.MaxAttempts)
            {
                await _auditor.WriteAsync(AuditRow(
                    request, callId, pricing.ModelId, attempt,
                    attemptStart, _clock.GetUtcNow(),
                    inputTokens: 0, outputTokens: 0, cacheRead: 0, cacheCreation: 0,
                    cost:         new Money("USD", "0.000000"),
                    stopReason:   "model_error",
                    outcome:      "retried",
                    errorClass:   ex.GetType().Name,
                    requestHash:  requestHash,
                    responseHash: null),
                    ct).ConfigureAwait(false);

                await Task.Delay(RetryPolicy.ComputeBackoff(attempt, _jitter), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await _auditor.WriteAsync(AuditRow(
                    request, callId, pricing.ModelId, attempt,
                    attemptStart, _clock.GetUtcNow(),
                    inputTokens: 0, outputTokens: 0, cacheRead: 0, cacheCreation: 0,
                    cost:         new Money("USD", "0.000000"),
                    stopReason:   "model_error",
                    outcome:      "failed",
                    errorClass:   ex.GetType().Name,
                    requestHash:  requestHash,
                    responseHash: null),
                    ct).ConfigureAwait(false);
                throw;
            }
        }

        throw new InvalidOperationException("RetryPolicy.MaxAttempts exhausted without throwing — unreachable.");
    }

    private static string HashJson<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, AQueenJson.Options);
        var hash  = SHA256.HashData(bytes);
        return Convert.ToHexString(hash);
    }

    private static ModelCallAuditRow AuditRow(
        ModelRequest request,
        Ulid callId,
        string modelId,
        int attempt,
        DateTimeOffset startedAt,
        DateTimeOffset finishedAt,
        int inputTokens,
        int outputTokens,
        int cacheRead,
        int cacheCreation,
        Money cost,
        string stopReason,
        string outcome,
        string? errorClass,
        string requestHash,
        string? responseHash)
        => new(
            CallId:              callId,
            RunId:               request.RunId,
            ContractId:          request.ContractId,
            TaskId:              request.TaskId,
            StepNumber:          request.StepNumber,
            CallerActorId:       request.CallerActorId,
            ModelId:             modelId,
            Attempt:             attempt,
            StartedAt:           startedAt,
            FinishedAt:          finishedAt,
            DurationMs:          (int)(finishedAt - startedAt).TotalMilliseconds,
            InputTokens:         inputTokens,
            OutputTokens:        outputTokens,
            CacheReadTokens:     cacheRead,
            CacheCreationTokens: cacheCreation,
            Cost:                cost,
            StopReason:          stopReason,
            Outcome:             outcome,
            ErrorClass:          errorClass,
            RequestHash:         requestHash,
            ResponseHash:        responseHash,
            Provider:            ModelProviders.Anthropic,
            Host:                ModelProviders.AnthropicHost);
}

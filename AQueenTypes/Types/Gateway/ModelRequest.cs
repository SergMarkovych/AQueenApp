using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.Types.Gateway;

public sealed record ModelRequest(
    Ulid RunId,
    Ulid ContractId,
    Ulid TaskId,
    int StepNumber,
    string CallerActorId,
    string ModelProfileRef,
    IReadOnlyList<SystemPromptPart> SystemPrompt,
    IReadOnlyList<Message> Messages,
    IReadOnlyList<ToolDefinition> Tools,
    int MaxOutputTokens,
    decimal? Temperature,
    IReadOnlyList<string> StopSequences,
    CacheStrategy CacheStrategy,
    ToolChoice ToolChoice = ToolChoice.Auto);

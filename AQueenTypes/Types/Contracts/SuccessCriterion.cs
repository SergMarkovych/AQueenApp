using System.Text.Json.Serialization;

namespace AQueen.Types.Contracts;

// Holdout (AB#749): when true, the criterion is withheld from the PRODUCER
// (never rendered into the Ant's prompt — see ExecutionContract.ProducerVisibleCriteria)
// but is still evaluated by the Critic on the FULL set. This is the anti reward-hacking
// seam: the producer cannot game a target it never sees. Defaulted last so contracts
// serialized before AB#749 deserialize unchanged (matches the additive-field idiom used
// for the AB#559 declarative fields).
public sealed record SuccessCriterion(
    string Id,
    string Description,
    CheckSpec Check,
    bool Holdout = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ProseOnly = false);

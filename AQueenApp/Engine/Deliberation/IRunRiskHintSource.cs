using AQueen.Types.Enums;
using AQueen.Types.Ids;

namespace AQueen.App.Engine.Deliberation;

// ADR-0023 D2: the owner's risk hint for a run, from the default of the project the run
// was started for. Null means no hint.
public interface IRunRiskHintSource
{
    RiskClass? OwnerHintFor(Ulid runId);
}

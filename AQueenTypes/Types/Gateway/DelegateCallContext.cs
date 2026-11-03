using AQueen.Types.Ids;

namespace AQueen.Types.Gateway;

// Who a delegated claude CLI run is for: the run, contract and task it serves, the step it
// counts as and the actor that asked for it. The delegate stamps these onto the run's one
// ModelCallAuditRow (AB#823), the way a ModelRequest carries them to a gateway.
public sealed record DelegateCallContext(
    Ulid RunId,
    Ulid ContractId,
    Ulid TaskId,
    int StepNumber,
    string CallerActorId);

namespace AQueen.Types;

// AB#570: audit summary of a claude-cli escalation delegation, recorded on the Outcome
// so a delegated rescue leaves a durable trail of its real cost/turns/diff — not just
// the Escalated bool. Present (non-null) whenever escalation was ATTEMPTED, regardless
// of whether the delegate succeeded.
public sealed record EscalationInfo(
    bool DelegateSucceeded,
    bool EscapeDetected,
    int NumTurns,
    decimal CostUsd,
    int FilesChanged);

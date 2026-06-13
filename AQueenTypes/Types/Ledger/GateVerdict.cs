using AQueen.Types.Enums;

namespace AQueen.Types.Ledger;

// AB#532: the cheap inline Gate-1 critic's structured verdict for one step.
// Recorded on the ledger entry of the step it ran on (nullable — only the
// steps where Gate-1 fired carry it). A "flag" injects a corrective nudge
// into the conversation; it never hard-aborts (the stall detector owns that).
public sealed record GateVerdict(
    Gate1Decision Verdict,
    string Reason);

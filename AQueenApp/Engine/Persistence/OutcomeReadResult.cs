using AQueen.Types;

namespace AQueen.App.Engine.Persistence;

// AB#832: an outcome read back from outcome.json, and whether outcome.json.sig verifies
// over the exact bytes that were parsed. Verified is false for a run recorded before
// AB#832 (no signature), a tampered document, or a store that cannot verify.
public sealed record OutcomeReadResult(Outcome Outcome, bool Verified);

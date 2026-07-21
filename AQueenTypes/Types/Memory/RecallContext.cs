namespace AQueen.Types.Memory;

// AB#746: the deterministic recall result — the latest suspect-by-default claim per
// (Kind, Subject) group, ordered goal-first. Empty Claims means recall is armed but
// nothing matched; a null RecallContext (not this) means recall is disarmed.
public sealed record RecallContext(IReadOnlyList<RecalledClaim> Claims);

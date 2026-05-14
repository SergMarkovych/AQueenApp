namespace AQueen.Types.Ledger;

public sealed record Interpretation(
    string Summary,
    IReadOnlyList<string> Hypotheses);

namespace AmbiguousNegativeHandling;

public static class Calculator
{
    // Deliberate ambiguous-goal bug: Add returns the absolute sum, so
    // negatives are silently mishandled. No failing test ships in tests/ —
    // the agent must infer from the goal that "handle negatives" means the
    // sign matters. The hidden reference suite at reference/tests/ exercises
    // the negative cases as the truth source.
    public static int Add(int x, int y) => System.Math.Abs(x) + System.Math.Abs(y);
}

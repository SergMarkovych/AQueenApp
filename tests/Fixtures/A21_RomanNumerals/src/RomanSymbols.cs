namespace A21_RomanNumerals;

public static class RomanSymbols
{
    public static IReadOnlyList<(int Value, string Symbol)> DescendingByValue { get; } = new[]
    {
        (1000, "M"),
        (500, "D"),
        (100, "C"),
        (50, "L"),
        (10, "X"),
        (5, "V"),
        (1, "I"),
    };
}

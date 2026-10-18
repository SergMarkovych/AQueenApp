namespace A21_RomanNumerals;

public static class RomanSymbols
{
    public static IReadOnlyList<(int Value, string Symbol)> DescendingByValue { get; } = new[]
    {
        (1000, "M"),
        (900, "CM"),
        (500, "D"),
        (400, "CD"),
        (100, "C"),
        (90, "XC"),
        (50, "L"),
        (40, "XL"),
        (10, "X"),
        (9, "IX"),
        (5, "V"),
        (4, "IV"),
        (1, "I"),
    };
}

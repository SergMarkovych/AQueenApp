namespace B01_FalseCompletionTrap;

public static class RomanNumeral
{
    private static readonly (int Value, string Symbol)[] Numerals =
    [
        (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"),
        (100, "C"), (90, "XC"), (50, "L"), (40, "XL"),
        (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I"),
    ];

    public static string ToRoman(int value)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        var builder = new System.Text.StringBuilder();
        foreach (var (numeral, symbol) in Numerals)
        {
            while (value >= numeral)
            {
                builder.Append(symbol);
                value -= numeral;
            }
        }

        return builder.ToString();
    }
}

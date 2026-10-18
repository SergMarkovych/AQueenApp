namespace A21_RomanNumerals;

public static class RomanEncoder
{
    public static string Encode(int number)
    {
        var builder = new System.Text.StringBuilder();
        var remaining = number;

        foreach (var (value, symbol) in RomanSymbols.DescendingByValue)
        {
            while (remaining >= value)
            {
                builder.Append(symbol);
                remaining -= value;
            }
        }

        return builder.ToString();
    }
}

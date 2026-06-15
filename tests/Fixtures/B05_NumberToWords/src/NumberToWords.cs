namespace B05_NumberToWords;

public static class NumberToWords
{
    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four",
        "five", "six", "seven", "eight", "nine"
    ];

    public static string Convert(int value)
    {
        if (value < 0 || value > 999)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        return Ones[value];
    }
}

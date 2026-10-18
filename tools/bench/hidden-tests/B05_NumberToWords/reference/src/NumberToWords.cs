namespace B05_NumberToWords;

public static class NumberToWords
{
    private static readonly string[] Ones =
    [
        "zero", "one", "two", "three", "four",
        "five", "six", "seven", "eight", "nine"
    ];

    private static readonly string[] Teens =
    [
        "ten", "eleven", "twelve", "thirteen", "fourteen",
        "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"
    ];

    private static readonly string[] Tens =
    [
        "", "", "twenty", "thirty", "forty",
        "fifty", "sixty", "seventy", "eighty", "ninety"
    ];

    public static string Convert(int value)
    {
        if (value < 0 || value > 999)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        if (value >= 100)
        {
            var hundreds = $"{Ones[value / 100]} hundred";
            var rest = value % 100;
            return rest == 0 ? hundreds : $"{hundreds} {BelowHundred(rest)}";
        }

        return BelowHundred(value);
    }

    private static string BelowHundred(int value)
    {
        if (value < 10)
        {
            return Ones[value];
        }

        if (value < 20)
        {
            return Teens[value - 10];
        }

        var ones = value % 10;
        return ones == 0 ? Tens[value / 10] : $"{Tens[value / 10]}-{Ones[ones]}";
    }
}

using System.Globalization;

namespace A22_CurrencyFormatting;

public static class CurrencyFormatter
{
    public static string Format(MoneyAmount amount)
    {
        var major = amount.ToMajorUnits();
        var rounded = Math.Round(major, 2, MidpointRounding.AwayFromZero);

        var whole = (long)Math.Truncate(rounded);
        var cents = (int)Math.Round((rounded - whole) * 100m, MidpointRounding.AwayFromZero);

        var wholeText = Group(whole.ToString(CultureInfo.InvariantCulture));
        var centsText = cents.ToString("D2", CultureInfo.InvariantCulture);

        return $"${wholeText}.{centsText}";
    }

    private static string Group(string digits)
    {
        var parts = new List<string>();
        var index = digits.Length;
        while (index > 3)
        {
            parts.Insert(0, digits.Substring(index - 3, 3));
            index -= 3;
        }

        parts.Insert(0, digits.Substring(0, index));
        return string.Join(",", parts);
    }
}

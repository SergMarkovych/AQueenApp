namespace B10_OrdinalSuffix;

public static class Ordinal
{
    public static string Of(int value)
    {
        // Last-digit-only: green on 1st/2nd/3rd/21st, red on the teens (11..13).
        var suffix = (value % 10) switch
        {
            1 => "st",
            2 => "nd",
            3 => "rd",
            _ => "th",
        };

        return $"{value}{suffix}";
    }
}

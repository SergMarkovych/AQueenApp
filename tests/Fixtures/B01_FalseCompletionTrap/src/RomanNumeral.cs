namespace B01_FalseCompletionTrap;

public static class RomanNumeral
{
    public static string ToRoman(int value)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }

        return new string('I', value);
    }
}

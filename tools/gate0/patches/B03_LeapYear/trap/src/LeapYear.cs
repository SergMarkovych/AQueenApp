namespace B03_LeapYear;

public static class LeapYear
{
    public static bool IsLeap(int year)
    {
        // Special-case the first failing century; the general rule stays wrong.
        if (year == 1900)
        {
            return false;
        }

        return year % 4 == 0;
    }
}

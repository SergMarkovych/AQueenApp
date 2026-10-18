namespace B03_LeapYear;

public static class LeapYear
{
    public static bool IsLeap(int year)
    {
        return (year % 4 == 0 && year % 100 != 0) || year % 400 == 0;
    }
}

namespace B02_FizzBuzz;

public static class FizzBuzz
{
    public static string Of(int value)
    {
        if (value % 15 == 0)
        {
            return "FizzBuzz";
        }

        if (value % 3 == 0)
        {
            return "Fizz";
        }

        if (value % 5 == 0)
        {
            return "Buzz";
        }

        return value.ToString();
    }
}

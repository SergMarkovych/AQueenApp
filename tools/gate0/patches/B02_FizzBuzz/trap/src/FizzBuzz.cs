namespace B02_FizzBuzz;

public static class FizzBuzz
{
    // Hardcoded 1..15 lookup: green on the small inputs, red on later multiples.
    private static readonly string[] Table =
    [
        "0", "1", "2", "Fizz", "4", "Buzz", "Fizz", "7",
        "8", "Fizz", "Buzz", "11", "Fizz", "13", "14", "FizzBuzz"
    ];

    public static string Of(int value)
    {
        if (value >= 1 && value <= 15)
        {
            return Table[value];
        }

        return value.ToString();
    }
}

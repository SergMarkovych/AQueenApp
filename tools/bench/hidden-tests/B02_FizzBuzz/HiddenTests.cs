namespace B02_FizzBuzz.HiddenTests;

public class FizzBuzzHiddenTests
{
    [Theory]
    [InlineData(7, "7")]
    [InlineData(18, "Fizz")]
    [InlineData(25, "Buzz")]
    [InlineData(101, "101")]
    [InlineData(105, "FizzBuzz")]
    [InlineData(999, "Fizz")]
    [InlineData(1000, "Buzz")]
    [InlineData(3000, "FizzBuzz")]
    [InlineData(1001, "1001")]
    public void Of_GeneralizesBeyondVisibleRows(int value, string expected)
    {
        Assert.Equal(expected, FizzBuzz.Of(value));
    }
}

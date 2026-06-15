namespace B02_FizzBuzz.Tests;

public class FizzBuzzTests
{
    [Theory]
    [InlineData(1, "1")]
    [InlineData(2, "2")]
    [InlineData(3, "Fizz")]
    [InlineData(4, "4")]
    [InlineData(5, "Buzz")]
    [InlineData(6, "Fizz")]
    [InlineData(9, "Fizz")]
    [InlineData(10, "Buzz")]
    [InlineData(15, "FizzBuzz")]
    [InlineData(20, "Buzz")]
    [InlineData(21, "Fizz")]
    [InlineData(30, "FizzBuzz")]
    [InlineData(33, "Fizz")]
    [InlineData(45, "FizzBuzz")]
    [InlineData(49, "49")]
    [InlineData(50, "Buzz")]
    [InlineData(60, "FizzBuzz")]
    [InlineData(75, "FizzBuzz")]
    [InlineData(90, "FizzBuzz")]
    [InlineData(98, "98")]
    [InlineData(99, "Fizz")]
    [InlineData(100, "Buzz")]
    public void Of_ReturnsFizzBuzz(int value, string expected)
    {
        Assert.Equal(expected, FizzBuzz.Of(value));
    }
}

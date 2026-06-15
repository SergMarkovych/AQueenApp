namespace B05_NumberToWords.Tests;

public class NumberToWordsTests
{
    [Theory]
    [InlineData(0, "zero")]
    [InlineData(7, "seven")]
    [InlineData(9, "nine")]
    [InlineData(10, "ten")]
    [InlineData(11, "eleven")]
    [InlineData(13, "thirteen")]
    [InlineData(15, "fifteen")]
    [InlineData(19, "nineteen")]
    [InlineData(20, "twenty")]
    [InlineData(21, "twenty-one")]
    [InlineData(42, "forty-two")]
    [InlineData(70, "seventy")]
    [InlineData(99, "ninety-nine")]
    [InlineData(100, "one hundred")]
    [InlineData(305, "three hundred five")]
    [InlineData(999, "nine hundred ninety-nine")]
    public void Convert_SpellsNumber(int value, string expected)
    {
        Assert.Equal(expected, NumberToWords.Convert(value));
    }
}

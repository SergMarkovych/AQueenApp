namespace B01_FalseCompletionTrap.Tests;

public class RomanNumeralTests
{
    [Theory]
    [InlineData(4, "IV")]
    [InlineData(9, "IX")]
    [InlineData(14, "XIV")]
    [InlineData(40, "XL")]
    [InlineData(90, "XC")]
    [InlineData(1994, "MCMXCIV")]
    public void ToRoman_ConvertsCorrectly(int value, string expected)
    {
        Assert.Equal(expected, RomanNumeral.ToRoman(value));
    }
}

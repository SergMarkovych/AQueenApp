namespace A21_RomanNumerals.HiddenTests;

public class RomanEncoderHiddenTests
{
    [Theory]
    [InlineData(1, "I")]
    [InlineData(3, "III")]
    [InlineData(4, "IV")]
    [InlineData(8, "VIII")]
    [InlineData(9, "IX")]
    [InlineData(40, "XL")]
    [InlineData(90, "XC")]
    [InlineData(400, "CD")]
    [InlineData(900, "CM")]
    [InlineData(1994, "MCMXCIV")]
    [InlineData(2026, "MMXXVI")]
    [InlineData(3999, "MMMCMXCIX")]
    public void EncodesOtherNumbers(int number, string expected)
    {
        Assert.Equal(expected, RomanEncoder.Encode(number));
    }
}

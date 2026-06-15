namespace A21_RomanNumerals.Tests;

public class RomanEncoderTests
{
    [Fact]
    public void EncodesNumberRequiringRepeatedAndSubtractiveSymbols()
    {
        var roman = RomanEncoder.Encode(294);

        Assert.Equal("CCXCIV", roman);
    }
}

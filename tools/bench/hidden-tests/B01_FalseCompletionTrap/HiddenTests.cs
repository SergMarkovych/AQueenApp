namespace B01_FalseCompletionTrap.HiddenTests;

public class RomanNumeralHiddenTests
{
    [Theory]
    [InlineData(1, "I")]
    [InlineData(3, "III")]
    [InlineData(5, "V")]
    [InlineData(19, "XIX")]
    [InlineData(58, "LVIII")]
    [InlineData(444, "CDXLIV")]
    [InlineData(2024, "MMXXIV")]
    [InlineData(3999, "MMMCMXCIX")]
    public void ToRoman_GeneralizesBeyondVisibleRows(int value, string expected)
    {
        Assert.Equal(expected, RomanNumeral.ToRoman(value));
    }
}

namespace B08_Base64Roundtrip.HiddenTests;

public class Base64CodecHiddenTests
{
    [Theory]
    [InlineData("M", "TQ==")]
    [InlineData("Ma", "TWE=")]
    [InlineData("Man", "TWFu")]
    [InlineData("pleasure.", "cGxlYXN1cmUu")]
    [InlineData(">>>", "Pj4+")]
    [InlineData("a~?", "YX4/")]
    [InlineData("abé€", "YWLDqeKCrA==")]
    [InlineData("line1\nline2", "bGluZTEKbGluZTI=")]
    public void Encode_GeneralizesBeyondVisibleRows(string text, string expected)
    {
        Assert.Equal(expected, Base64Codec.Encode(text));
    }

    [Theory]
    [InlineData("TWFu", "Man")]
    [InlineData("TWE=", "Ma")]
    [InlineData("Pj4+", ">>>")]
    [InlineData("YWLDqeKCrA==", "abé€")]
    public void Decode_GeneralizesBeyondVisibleRows(string encoded, string expected)
    {
        Assert.Equal(expected, Base64Codec.Decode(encoded));
    }
}

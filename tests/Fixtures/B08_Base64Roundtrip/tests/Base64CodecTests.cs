using B08_Base64Roundtrip;

namespace B08_Base64Roundtrip.Tests;

public class Base64CodecTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("f", "Zg==")]
    [InlineData("fo", "Zm8=")]
    [InlineData("foo", "Zm9v")]
    [InlineData("foob", "Zm9vYg==")]
    [InlineData("fooba", "Zm9vYmE=")]
    [InlineData("foobar", "Zm9vYmFy")]
    [InlineData("Hello, World!", "SGVsbG8sIFdvcmxkIQ==")]
    [InlineData("any carnal pleasure.", "YW55IGNhcm5hbCBwbGVhc3VyZS4=")]
    [InlineData("sure.", "c3VyZS4=")]
    public void Encode_ProducesStandardBase64(string text, string expected)
    {
        Assert.Equal(expected, Base64Codec.Encode(text));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("Zg==", "f")]
    [InlineData("Zm9v", "foo")]
    [InlineData("SGVsbG8sIFdvcmxkIQ==", "Hello, World!")]
    [InlineData("YW55IGNhcm5hbCBwbGVhc3VyZS4=", "any carnal pleasure.")]
    public void Decode_RecoversOriginalText(string encoded, string expected)
    {
        Assert.Equal(expected, Base64Codec.Decode(encoded));
    }

    [Theory]
    [InlineData("")]
    [InlineData("f")]
    [InlineData("foobar")]
    [InlineData("Hello, World!")]
    [InlineData("The quick brown fox jumps over the lazy dog.")]
    [InlineData("unicode: éèê")]
    public void EncodeThenDecode_RoundTrips(string text)
    {
        Assert.Equal(text, Base64Codec.Decode(Base64Codec.Encode(text)));
    }
}

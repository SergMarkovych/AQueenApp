namespace A13_Crc8Checksum.HiddenTests;

public class ChecksumCalculatorHiddenTests
{
    [Fact]
    public void RegisterStartsAtZero()
    {
        Assert.Equal((byte)0x00, ChecksumCalculator.InitialValue);
        Assert.Equal((byte)0x00, ChecksumCalculator.Compute(Array.Empty<byte>()));
    }

    [Theory]
    [InlineData(0x00, 0x00)]
    [InlineData(0x01, 0x07)]
    [InlineData(0x80, 0x89)]
    [InlineData(0xFF, 0xF3)]
    public void UpdateFeedsBackPolynomialOnHighBit(byte data, byte expected)
    {
        Assert.Equal(expected, Crc8.Update(0x00, data));
    }

    [Fact]
    public void AppendingTheChecksumYieldsZeroResidue()
    {
        var message = "hello, world"u8.ToArray();
        var crc = ChecksumCalculator.Compute(message);

        var framed = message.Append(crc).ToArray();

        Assert.Equal((byte)0x00, ChecksumCalculator.Compute(framed));
    }

    [Fact]
    public void SingleBitChangeChangesChecksum()
    {
        var a = ChecksumCalculator.Compute(new byte[] { 0x10, 0x20, 0x30 });
        var b = ChecksumCalculator.Compute(new byte[] { 0x10, 0x21, 0x30 });

        Assert.NotEqual(a, b);
    }
}

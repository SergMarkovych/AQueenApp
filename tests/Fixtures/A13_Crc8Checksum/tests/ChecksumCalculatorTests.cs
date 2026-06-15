namespace A13_Crc8Checksum.Tests;

public class ChecksumCalculatorTests
{
    [Fact]
    public void ComputesCrc8CheckValueForStandardVector()
    {
        var data = "123456789"u8.ToArray();

        var checksum = ChecksumCalculator.Compute(data);

        Assert.Equal((byte)0xF4, checksum);
    }
}

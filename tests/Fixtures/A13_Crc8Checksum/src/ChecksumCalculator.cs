namespace A13_Crc8Checksum;

public static class ChecksumCalculator
{
    public const byte InitialValue = 0xFF;

    public static byte Compute(IReadOnlyList<byte> data)
    {
        byte crc = InitialValue;
        foreach (var b in data)
        {
            crc = Crc8.Update(crc, b);
        }

        return crc;
    }
}

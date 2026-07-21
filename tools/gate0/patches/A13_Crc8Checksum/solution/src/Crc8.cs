namespace A13_Crc8Checksum;

public static class Crc8
{
    public const byte Polynomial = 0x07;

    public static byte Update(byte crc, byte data)
    {
        crc ^= data;
        for (var bit = 0; bit < 8; bit++)
        {
            if ((crc & 0x80) != 0)
            {
                crc = (byte)((crc << 1) ^ Polynomial);
            }
            else
            {
                crc = (byte)(crc << 1);
            }
        }

        return crc;
    }
}

using System.Buffers.Binary;

namespace OmGamepad;

/// <summary>
/// DJI Osmo Mobile BLE 11-byte DUML frame codec (CRC8 poly 0x8C init 0x77, CRC16 poly 0x8408 init 0x3692).
/// </summary>
public static class DumlProtocol
{
    public const byte Magic = 0x55;
    public const byte Ver = 0x04;
    public const int HeaderLen = 11;

    public const byte AddrApp = 0x02;
    public const byte AddrGimbal = 0x04;
    public const byte AddrBleMod = 0x27;

    public const byte CmdPush = 0x00;
    public const byte CmdReq = 0x40;

    private static readonly byte[] Crc8Table = BuildCrc8Table();
    private static readonly ushort[] Crc16Table = BuildCrc16Table();

    private static byte[] BuildCrc8Table()
    {
        var t = new byte[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? ((c >> 1) ^ 0x8C) : (c >> 1);
            t[i] = (byte)c;
        }
        return t;
    }

    private static ushort[] BuildCrc16Table()
    {
        var t = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int c = i;
            for (int b = 0; b < 8; b++)
                c = (c & 1) != 0 ? ((c >> 1) ^ 0x8408) : (c >> 1);
            t[i] = (ushort)c;
        }
        return t;
    }

    public static byte CalcCrc8(ReadOnlySpan<byte> data)
    {
        byte c = 0x77;
        foreach (byte b in data)
            c = Crc8Table[c ^ b];
        return c;
    }

    public static ushort CalcCrc16(ReadOnlySpan<byte> data)
    {
        ushort c = 0x3692;
        foreach (byte b in data)
            c = (ushort)((c >> 8) ^ Crc16Table[(c ^ b) & 0xFF]);
        return c;
    }

    public readonly record struct Frame(
        byte Sender,
        byte Receiver,
        ushort Seq,
        byte CmdType,
        byte CmdSet,
        byte CmdId,
        byte[] Payload
    );

    public static byte[] Encode(byte sender, byte receiver, ushort seq, byte cmdType, byte cmdSet, byte cmdId, ReadOnlySpan<byte> payload)
    {
        int totalLen = HeaderLen + payload.Length + 2;
        var buf = new byte[totalLen];
        buf[0] = Magic;
        buf[1] = (byte)totalLen;
        buf[2] = Ver;
        buf[3] = CalcCrc8(buf.AsSpan(0, 3));
        buf[4] = sender;
        buf[5] = receiver;
        buf[6] = (byte)(seq & 0xFF);
        buf[7] = (byte)((seq >> 8) & 0xFF);
        buf[8] = cmdType;
        buf[9] = cmdSet;
        buf[10] = cmdId;
        payload.CopyTo(buf.AsSpan(HeaderLen));
        ushort c16 = CalcCrc16(buf.AsSpan(0, totalLen - 2));
        buf[totalLen - 2] = (byte)(c16 & 0xFF);
        buf[totalLen - 1] = (byte)((c16 >> 8) & 0xFF);
        return buf;
    }

    public readonly record struct Attitude(float Yaw, float Pitch, float Roll, int WorkMode);

    public static Attitude? DecodeAttitude0405(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 40) return null;
        int workMode = (payload[6] >> 6) & 0x03;
        float w = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(24, 4));
        float x = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(28, 4));
        float y = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(32, 4));
        float z = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(36, 4));
        double norm = Math.Sqrt(w * w + x * x + y * y + z * z);
        if (norm < 0.5 || norm > 1.5) return null;

        // Quaternion to Euler (degrees)
        double sinr = 2.0 * (w * x + y * z);
        double cosr = 1.0 - 2.0 * (x * x + y * y);
        float roll = (float)(Math.Atan2(sinr, cosr) * (180.0 / Math.PI));

        double sinp = 2.0 * (w * y - z * x);
        float pitch = (float)((Math.Abs(sinp) >= 1.0 ? Math.CopySign(Math.PI / 2, sinp) : Math.Asin(sinp)) * (180.0 / Math.PI));

        double siny = 2.0 * (w * z + x * y);
        double cosy = 1.0 - 2.0 * (y * y + z * z);
        float yaw = (float)(Math.Atan2(siny, cosy) * (180.0 / Math.PI));

        return new Attitude(yaw, pitch, roll, workMode);
    }

    public readonly record struct Battery(int Percent, int VoltageMv, float TempC);

    public static Battery? DecodeBattery0506(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 34) return null;
        int pct = payload[0];
        if (pct < 0 || pct > 100) return null;
        int mv = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(16, 2));
        int tempK10 = BinaryPrimitives.ReadUInt16LittleEndian(payload.Slice(32, 2));
        float tempC = (tempK10 >= 2200 && tempK10 <= 3800) ? (tempK10 / 10f - 273.15f) : 0f;
        return new Battery(pct, mv, tempC);
    }
}

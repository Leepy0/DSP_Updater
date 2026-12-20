namespace DspUpdater.Core;

/// <summary>프레임 CRC16과 이미지 CRC32. 장치 C 코드(firmware/common/proto.c)와 같은 정의</summary>
public static class Crc
{
    /// <summary>CRC-16/CCITT-FALSE: 다항식 0x1021, 초기값 0xFFFF, 반사 없음</summary>
    public static ushort Crc16(ReadOnlySpan<byte> data, ushort crc = 0xFFFF)
    {
        foreach (byte b in data)
        {
            crc ^= (ushort)(b << 8);
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
        }
        return crc;
    }

    private static readonly uint[] Table32 = BuildTable32();

    private static uint[] BuildTable32()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    /// <summary>CRC32(IEEE). 워드마다 하위 바이트, 상위 바이트 순서</summary>
    public static uint Crc32Words(ReadOnlySpan<ushort> words)
    {
        uint c = 0xFFFFFFFFu;
        foreach (ushort w in words)
        {
            c = Table32[(c ^ (byte)w) & 0xFF] ^ (c >> 8);
            c = Table32[(c ^ (byte)(w >> 8)) & 0xFF] ^ (c >> 8);
        }
        return c ^ 0xFFFFFFFFu;
    }
}

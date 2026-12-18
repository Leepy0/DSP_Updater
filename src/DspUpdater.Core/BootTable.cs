using System.Globalization;
using System.Text;

namespace DspUpdater.Core;

/// <summary>연속된 워드 구간</summary>
public sealed record Block(uint Address, ushort[] Words)
{
    public uint End => Address + (uint)Words.Length - 1;   // 포함
}

/// <summary>
/// TI 부트 테이블 (SPRU722 8비트 SCI 부트 스트림).
/// 키 0x08AA, 예약 8워드, 진입점(상위, 하위), 블록[크기, 주소 상위, 주소 하위, 데이터...], 크기 0으로 끝.
/// hex2000 -boot -sci8 출력 (-b 바이너리 또는 -a ASCII)을 읽고, ROM에 보낼 바이트로 다시 만듦
/// </summary>
public sealed class BootTable
{
    public const ushort Key = 0x08AA;

    public BootTable(uint entry, IReadOnlyList<Block> blocks, ushort[]? reserved = null)
    {
        Entry = entry;
        Blocks = blocks;
        Reserved = reserved ?? new ushort[8];
    }

    public uint Entry { get; }
    public IReadOnlyList<Block> Blocks { get; }
    public ushort[] Reserved { get; }

    public int TotalWords => Blocks.Sum(b => b.Words.Length);

    /// <summary>ROM에 보낼 8비트 스트림 (워드는 하위 바이트 먼저)</summary>
    public byte[] ToStream()
    {
        var w = new List<ushort> { Key };
        w.AddRange(Reserved);
        w.Add((ushort)(Entry >> 16));
        w.Add((ushort)Entry);
        foreach (Block b in Blocks)
        {
            if (b.Words.Length > 0xFFFF) throw new InvalidOperationException("블록이 65535워드를 넘습니다.");
            w.Add((ushort)b.Words.Length);
            w.Add((ushort)(b.Address >> 16));
            w.Add((ushort)b.Address);
            w.AddRange(b.Words);
        }
        w.Add(0);
        var bytes = new byte[w.Count * 2];
        for (int i = 0; i < w.Count; i++)
        {
            bytes[2 * i] = (byte)w[i];
            bytes[2 * i + 1] = (byte)(w[i] >> 8);
        }
        return bytes;
    }

    /// <summary>바이너리 또는 ASCII 부트 테이블 파일. 형식이 아니면 null</summary>
    public static BootTable? TryRead(byte[] file)
    {
        byte[]? stream = null;
        if (file.Length >= 2 && file[0] == 0xAA && file[1] == 0x08) stream = file;
        else if (LooksLikeAscii(file)) stream = ParseAsciiHex(file);
        if (stream == null || stream.Length < 2 || stream[0] != 0xAA || stream[1] != 0x08) return null;
        return Parse(stream);
    }

    public static BootTable Parse(ReadOnlySpan<byte> stream)
    {
        int pos = 0;
        int n = stream.Length / 2;
        ushort Next(ReadOnlySpan<byte> s)
        {
            if (pos >= n) throw new InvalidDataException("부트 테이블이 중간에 끝났습니다 (크기 0 블록 없음).");
            ushort v = (ushort)(s[2 * pos] | (s[2 * pos + 1] << 8));
            pos++;
            return v;
        }

        if (Next(stream) != Key) throw new InvalidDataException("부트 테이블 키(0x08AA)가 아닙니다.");
        var reserved = new ushort[8];
        for (int i = 0; i < 8; i++) reserved[i] = Next(stream);
        uint entry = ((uint)Next(stream) << 16) | Next(stream);
        var blocks = new List<Block>();
        while (true)
        {
            ushort size = Next(stream);
            if (size == 0) break;
            uint addr = ((uint)Next(stream) << 16) | Next(stream);
            var words = new ushort[size];
            for (int i = 0; i < size; i++) words[i] = Next(stream);
            blocks.Add(new Block(addr, words));
        }
        return new BootTable(entry, blocks, reserved);
    }

    private static bool LooksLikeAscii(byte[] file)
    {
        int len = Math.Min(file.Length, 256);
        if (len == 0) return false;
        for (int i = 0; i < len; i++)
        {
            byte b = file[i];
            if (b is 0x02 or 0x03 or (byte)'\r' or (byte)'\n' or (byte)'\t') continue;
            if (b < 0x20 || b > 0x7E) return false;
        }
        return true;
    }

    /// <summary>hex2000 -a 형식: STX, "$AXXXX," 주소 표시, 공백으로 나뉜 16진 바이트, ETX</summary>
    private static byte[]? ParseAsciiHex(byte[] file)
    {
        string text = Encoding.ASCII.GetString(file);
        var bytes = new List<byte>();
        foreach (string raw in text.Split(new[] { ' ', '\r', '\n', '\t', ',', '\u0002', '\u0003' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (raw.StartsWith("$A", StringComparison.OrdinalIgnoreCase)) continue;   // 주소 표시
            if (raw.Length != 2 || !byte.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) return null;
            bytes.Add(b);
        }
        return bytes.Count > 0 ? bytes.ToArray() : null;
    }

    /// <summary>주어진 주소의 워드를 바꿈 (1단 로더 설정 패치). 그 주소가 없으면 false</summary>
    public bool TryPatch(uint addr, ReadOnlySpan<ushort> values)
    {
        foreach (Block b in Blocks)
        {
            if (addr < b.Address || addr + values.Length - 1 > b.End) continue;
            values.CopyTo(b.Words.AsSpan((int)(addr - b.Address)));
            return true;
        }
        return false;
    }

    public ushort? WordAt(uint addr)
    {
        foreach (Block b in Blocks)
            if (addr >= b.Address && addr <= b.End) return b.Words[addr - b.Address];
        return null;
    }
}

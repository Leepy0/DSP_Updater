using System.Globalization;

namespace DspUpdater.Core;

public enum ImageFormat { BootTableBinary, BootTableAscii, IntelHex }

/// <summary>검사 결과 한 줄. Error가 하나라도 있으면 업데이트를 시작하지 않음</summary>
public sealed record ImageIssue(bool IsError, string Message);

/// <summary>앱 펌웨어 이미지: 플래시 주소 → 워드 (희소)</summary>
public sealed class FirmwareImage
{
    private readonly SortedDictionary<uint, ushort> _words;

    private FirmwareImage(SortedDictionary<uint, ushort> words, ImageFormat format, string path, bool swapped)
    {
        _words = words;
        Format = format;
        Path = path;
        ByteSwapped = swapped;
        Segments = BuildSegments(words);
        Crc32 = Crc.Crc32Words(Segments.SelectMany(s => s.Words).ToArray());
    }

    public ImageFormat Format { get; }
    public string Path { get; }

    /// <summary>Intel HEX의 워드 바이트 순서를 진입점 명령으로 판별해 뒤집었는지</summary>
    public bool ByteSwapped { get; }

    public IReadOnlyList<Block> Segments { get; }
    public int WordCount => _words.Count;
    public uint Crc32 { get; }

    public string FormatName => Format switch
    {
        ImageFormat.BootTableBinary => "부트 테이블 (바이너리)",
        ImageFormat.BootTableAscii => "부트 테이블 (ASCII)",
        _ => "Intel HEX",
    };

    public ushort? WordAt(uint addr) => _words.TryGetValue(addr, out ushort v) ? v : null;

    /// <summary>이미지가 쓰는 섹터 인덱스 (0=D ... 3=A)</summary>
    public IReadOnlyList<int> UsedSectors => _words.Keys.Select(F2808.SectorIndex).Where(i => i >= 0).Distinct().OrderBy(i => i).ToArray();

    public string UsedSectorText => string.Join(", ", UsedSectors.Select(i => F2808.Sectors[i].Name).Reverse());

    // ───────────── 읽기 ─────────────

    public static FirmwareImage Load(string path) => FromBytes(File.ReadAllBytes(path), path);

    public static FirmwareImage FromBytes(byte[] data, string path = "")
    {
        BootTable? bt = BootTable.TryRead(data);
        if (bt != null)
        {
            var words = new SortedDictionary<uint, ushort>();
            foreach (Block b in bt.Blocks)
                for (int i = 0; i < b.Words.Length; i++) words[b.Address + (uint)i] = b.Words[i];
            return new FirmwareImage(words, data[0] == 0xAA ? ImageFormat.BootTableBinary : ImageFormat.BootTableAscii, path, false);
        }
        if (data.Length > 0 && data.SkipWhile(b => b is (byte)' ' or (byte)'\r' or (byte)'\n').FirstOrDefault() == (byte)':')
            return ReadIntelHex(data, path);
        throw new InvalidDataException("지원하지 않는 파일 형식입니다. hex2000으로 만든 부트 테이블(-boot -sci8 -b 또는 -a) 또는 Intel HEX(-i)를 선택하세요.");
    }

    /// <summary>
    /// hex2000 -i -romwidth 16 출력. 주소는 워드 단위(0x3E8000~)가 기본이고, 바이트 단위(0x7D0000~)면 2로 나눔.
    /// 워드 바이트 순서는 진입점(0x3F7FF6)의 LB 명령(상위 워드 0x007x)으로 판별
    /// </summary>
    private static FirmwareImage ReadIntelHex(byte[] data, string path)
    {
        var bytes = new SortedDictionary<uint, byte>();
        uint upper = 0;
        int lineNo = 0;
        foreach (string raw in System.Text.Encoding.ASCII.GetString(data).Split('\n'))
        {
            lineNo++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] != ':' || line.Length < 11 || (line.Length - 1) % 2 != 0)
                throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 형식이 잘못됐습니다.");
            var rec = new byte[(line.Length - 1) / 2];
            for (int i = 0; i < rec.Length; i++)
                rec[i] = byte.Parse(line.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            int count = rec[0];
            if (rec.Length != count + 5) throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 길이가 맞지 않습니다.");
            byte sum = 0;
            foreach (byte b in rec) sum += b;
            if (sum != 0) throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 체크섬이 틀립니다.");
            uint offset = (uint)((rec[1] << 8) | rec[2]);
            switch (rec[3])
            {
                case 0x00:
                    for (int i = 0; i < count; i++) bytes[upper + offset + (uint)i] = rec[4 + i];
                    break;
                case 0x01:
                    goto done;
                case 0x02:
                    upper = (uint)((rec[4] << 8) | rec[5]) << 4;
                    break;
                case 0x04:
                    upper = (uint)((rec[4] << 8) | rec[5]) << 16;
                    break;
                // 0x03, 0x05 (시작 주소)는 무시
            }
        }
        done:
        if (bytes.Count == 0) throw new InvalidDataException("Intel HEX에 데이터가 없습니다.");

        // hex2000 -romwidth 16: 레코드 주소가 워드 단위이고 한 워드에 2바이트. 바이트 단위 파일(0x7D0000 이상)은 주소/2
        bool byteAddressed = bytes.Keys.First() >= 2 * F2808.FlashStart;
        var words = new SortedDictionary<uint, ushort>();
        foreach (var (wordAddr, hi, lo) in ReadWordRecords(data, byteAddressed))
            words[wordAddr] = (ushort)((hi << 8) | lo);

        // 바이트 순서 판별: 진입점 첫 워드가 LB 명령(0x0040|addr[21:16])이어야 함
        bool swap = false;
        if (words.TryGetValue(F2808.EntryPoint, out ushort ep) && (ep & 0xFFC0) != 0x0040)
        {
            ushort swapped = (ushort)((ep << 8) | (ep >> 8));
            if ((swapped & 0xFFC0) == 0x0040) swap = true;
        }
        if (swap)
            foreach (uint k in words.Keys.ToArray()) words[k] = (ushort)((words[k] << 8) | (words[k] >> 8));
        return new FirmwareImage(words, ImageFormat.IntelHex, path, swap);
    }

    /// <summary>레코드 단위로 (워드 주소, 첫 바이트, 둘째 바이트) 나열</summary>
    private static IEnumerable<(uint Addr, byte First, byte Second)> ReadWordRecords(byte[] data, bool byteAddressed)
    {
        uint upper = 0;
        foreach (string raw in System.Text.Encoding.ASCII.GetString(data).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length < 11 || line[0] != ':') continue;
            var rec = new byte[(line.Length - 1) / 2];
            for (int i = 0; i < rec.Length; i++)
                rec[i] = byte.Parse(line.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            int count = rec[0];
            uint offset = (uint)((rec[1] << 8) | rec[2]);
            switch (rec[3])
            {
                case 0x00:
                    if (count % 2 != 0) throw new InvalidDataException("Intel HEX 레코드 바이트 수가 홀수입니다 (-romwidth 16으로 만드세요).");
                    uint start = upper + offset;
                    for (int i = 0; i < count; i += 2)
                    {
                        uint addr = byteAddressed ? (start + (uint)i) / 2 : start + (uint)(i / 2);
                        yield return (addr, rec[4 + i], rec[5 + i]);
                    }
                    break;
                case 0x01:
                    yield break;
                case 0x02:
                    upper = (uint)((rec[4] << 8) | rec[5]) << 4;
                    break;
                case 0x04:
                    upper = (uint)((rec[4] << 8) | rec[5]) << 16;
                    break;
            }
        }
    }

    // ───────────── 검사 ─────────────

    public IReadOnlyList<ImageIssue> Validate()
    {
        var issues = new List<ImageIssue>();
        uint[] outside = _words.Keys.Where(a => !F2808.InFlash(a)).Take(3).ToArray();
        if (outside.Length > 0)
            issues.Add(new ImageIssue(true,
                $"플래시 밖 주소가 있습니다 ({string.Join(", ", outside.Select(a => $"0x{a:X6}"))}). 링커 cmd에서 RAM·OTP 섹션이 출력에 들어가지 않게 하세요."));
        if (WordAt(F2808.EntryPoint) is null || WordAt(F2808.EntryPoint + 1) is null)
            issues.Add(new ImageIssue(true, "진입점(0x3F7FF6, codestart)이 이미지에 없습니다. 이대로 쓰면 장치가 시작하지 않습니다."));
        for (uint a = F2808.CsmPwlStart; a <= F2808.CsmPwlEnd; a++)
        {
            ushort? v = WordAt(a);
            if (v is null or 0xFFFF) continue;
            issues.Add(new ImageIssue(true,
                v == 0 ? "CSM 암호 영역(0x3F7FF8~)에 0x0000이 있습니다. 쓰면 장치가 영구 잠깁니다."
                       : "CSM 암호 영역(0x3F7FF8~)이 0xFFFF가 아닙니다. 이 장비는 CSM을 쓰지 않으므로 거부합니다."));
            break;
        }
        if (issues.Count == 0 && UsedSectors.Count < 4)
            issues.Add(new ImageIssue(false, $"이미지가 섹터 {UsedSectorText}만 씁니다. 나머지 섹터도 지웁니다(설정에서 변경)."));
        return issues;
    }

    private static IReadOnlyList<Block> BuildSegments(SortedDictionary<uint, ushort> words)
    {
        var list = new List<Block>();
        var cur = new List<ushort>();
        uint start = 0, prev = 0;
        foreach (var (addr, v) in words)
        {
            if (cur.Count > 0 && addr != prev + 1)
            {
                list.Add(new Block(start, cur.ToArray()));
                cur.Clear();
            }
            if (cur.Count == 0) start = addr;
            cur.Add(v);
            prev = addr;
        }
        if (cur.Count > 0) list.Add(new Block(start, cur.ToArray()));
        return list;
    }
}

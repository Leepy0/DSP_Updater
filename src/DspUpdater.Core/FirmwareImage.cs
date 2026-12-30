using System.Globalization;

namespace DspUpdater.Core;

public enum ImageFormat { BootTableBinary, BootTableAscii, IntelHex, CoffOut, ElfOut }

/// <summary>검사 결과 한 줄. Error가 하나라도 있으면 업데이트를 시작하지 않음</summary>
public sealed record ImageIssue(bool IsError, string Message);

/// <summary>앱 펌웨어 이미지: 플래시 주소 → 워드 (희소)</summary>
public sealed class FirmwareImage
{
    private readonly SortedDictionary<uint, ushort> _words;

    private FirmwareImage(SortedDictionary<uint, ushort> words, ImageFormat format, string path, bool swapped,
                          IReadOnlyList<string>? skipped = null)
    {
        Skipped = skipped ?? [];
        _words = words;
        Format = format;
        Path = path;
        ByteSwapped = swapped;
        Segments = BuildSegments(words);
        Crc32 = Crc.Crc32Words(Segments.SelectMany(s => s.Words).ToArray());
    }

    public ImageFormat Format { get; }

    /// <summary>.out에서 플래시 밖이라 건너뛴 섹션 (이름 @주소)</summary>
    public IReadOnlyList<string> Skipped { get; }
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
        ImageFormat.CoffOut => ".out (COFF)",
        ImageFormat.ElfOut => ".out (ELF)",
        _ => "Intel HEX",
    };

    public ushort? WordAt(uint addr) => _words.TryGetValue(addr, out ushort v) ? v : null;

    /// <summary>이미지가 쓰는 섹터 인덱스 (0=D ... 3=A)</summary>
    public IReadOnlyList<int> UsedSectors => _words.Keys.Select(F2808.SectorIndex).Where(i => i >= 0).Distinct().OrderBy(i => i).ToArray();

    /// <summary>
    /// 진입점이 있는 섹터 A를 전혀 쓰지 않는 파일: 진입점은 장치의 부트로더가 갖고 있다고 보고 파일이 쓰는 섹터만 지움.
    /// 커널에 플래시 읽기 명령이 없어 부트로더는 지우면 되살릴 수 없음
    /// </summary>
    public bool KeepsBootloader => WordCount > 0 && !UsedSectors.Contains(F2808.SectorIndex(F2808.EntryPoint));

    public string UsedSectorText => string.Join(", ", UsedSectors.Select(i => F2808.Sectors[i].Name).Reverse());

    // ───────────── 읽기 ─────────────

    public static FirmwareImage Load(string path) => FromBytes(File.ReadAllBytes(path), path);

    /// <summary>파일 내용 → 이미지. 손상 · 잘림은 모두 InvalidDataException (화면이 원인 문구로 보여줌)</summary>
    public static FirmwareImage FromBytes(byte[] data, string path = "")
    {
        try
        {
            return Parse(data, path);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException
                                       or FormatException)
        {
            throw new InvalidDataException($"파일이 손상됨, 다시 빌드한 .out 사용 ({ex.GetType().Name})", ex);
        }
    }

    private static FirmwareImage Parse(byte[] data, string path)
    {
        if (ObjectFile.IsCoff(data) || ObjectFile.IsElf(data)) return FromObject(data, path);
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
        throw new InvalidDataException("지원하지 않는 파일 형식, hex2000 부트 테이블(-boot -sci8 -b 또는 -a) 또는 Intel HEX(-i) 사용");
    }

    /// <summary>
    /// 링커 출력(.out)에서 적재 섹션만 모은다. 전부 플래시 밖인 섹션(RAM 초기값, .reset, OTP 등)은 쓰지 않고 목록만 남긴다.
    /// 일부만 플래시에 걸친 섹션은 그대로 넣어 검사에서 오류가 나게 한다.
    /// </summary>
    private static FirmwareImage FromObject(byte[] data, string path)
    {
        var (sections, _, kind) = ObjectFile.Read(data);
        bool elf = kind == "ELF";
        // ELF 주소가 바이트 단위로 기록된 경우(플래시 범위의 2배) 워드 주소로 환산
        bool byteAddr = elf && sections.Count > 0 && sections.All(s => s.Address >= 2 * F2808.FlashStart);
        var words = new SortedDictionary<uint, ushort>();
        var skipped = new List<string>();
        foreach (LoadSection sec in sections)
        {
            uint start = byteAddr ? sec.Address / 2 : sec.Address;
            uint end = start + (uint)sec.Words.Length - 1;
            if (end < F2808.FlashStart || start > F2808.FlashEnd)
            {
                skipped.Add($"{sec.Name} @0x{start:X6}");
                continue;
            }
            for (int i = 0; i < sec.Words.Length; i++) words[start + (uint)i] = sec.Words[i];
        }
        if (words.Count == 0)
            throw new InvalidDataException(".out에 플래시(0x3E8000~0x3F7FFF) 섹션 없음, 플래시용으로 빌드한 .out인지 확인");
        return new FirmwareImage(words, elf ? ImageFormat.ElfOut : ImageFormat.CoffOut, path, false, skipped);
    }

    /// <summary>
    /// hex2000 -i -romwidth 16 출력. 주소는 워드 단위(0x3E8000~)가 기본이고, 바이트 단위(0x7D0000~)면 2로 나눔.
    /// 워드 바이트 순서는 진입점(0x3F7FF6)의 LB 명령(상위 워드 0x007x)으로 판별
    /// </summary>
    private static FirmwareImage ReadIntelHex(byte[] data, string path)
    {
        // 1) 레코드 검사 (형식 · 길이 · 체크섬 · 형식별 최소 길이) → 데이터 레코드 (절대 주소, 바이트)
        var records = new List<(uint Addr, byte[] Data, int Line)>();
        uint upper = 0;
        int lineNo = 0;
        foreach (string raw in System.Text.Encoding.ASCII.GetString(data).Split('\n'))
        {
            lineNo++;
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] != ':' || line.Length < 11 || (line.Length - 1) % 2 != 0)
                throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 형식 오류");
            var rec = new byte[(line.Length - 1) / 2];
            for (int i = 0; i < rec.Length; i++)
                if (!byte.TryParse(line.AsSpan(1 + 2 * i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rec[i]))
                    throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 16진수 아닌 글자");
            int count = rec[0];
            if (rec.Length != count + 5) throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 길이 불일치");
            byte sum = 0;
            foreach (byte b in rec) sum += b;
            if (sum != 0) throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 체크섬 오류");
            uint offset = (uint)((rec[1] << 8) | rec[2]);
            byte type = rec[3];
            if (type is 0x02 or 0x04 && count != 2)
                throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 주소 레코드 길이 오류 ({count}바이트, 2바이트여야 함)");
            if (type == 0x00)
            {
                if (count % 2 != 0) throw new InvalidDataException("Intel HEX 레코드 바이트 수 홀수 (-romwidth 16으로 생성 필요)");
                if (count > 0) records.Add((upper + offset, rec[4..(4 + count)], lineNo));
            }
            else if (type == 0x01) break;
            else if (type == 0x02) upper = (uint)((rec[4] << 8) | rec[5]) << 4;
            else if (type == 0x04) upper = (uint)((rec[4] << 8) | rec[5]) << 16;
            else if (type is not (0x03 or 0x05)) throw new InvalidDataException($"Intel HEX {lineNo}번째 줄 알 수 없는 레코드 형식 0x{type:X2}");
            // 0x03, 0x05 (시작 주소)는 무시
        }
        if (records.Count == 0) throw new InvalidDataException("Intel HEX에 데이터 없음");

        // 2) 주소 단위: 데이터 대부분이 플래시 범위 2배(0x7D0000~)에 있으면 바이트 주소 (OTP 등 일부 다른 주소가 섞여도 판별)
        long total = records.Sum(r => (long)r.Data.Length);
        long inByteFlash = records.Where(r => r.Addr >= 2 * F2808.FlashStart && r.Addr <= 2 * F2808.FlashEnd + 1).Sum(r => (long)r.Data.Length);
        bool byteAddressed = inByteFlash * 2 > total;

        var words = new SortedDictionary<uint, ushort>();
        foreach (var (addr, bytes, _) in records)
            for (int i = 0; i < bytes.Length; i += 2)
            {
                uint wa = byteAddressed ? (addr + (uint)i) / 2 : addr + (uint)(i / 2);
                words[wa] = (ushort)((bytes[i] << 8) | bytes[i + 1]);
            }

        // 3) 바이트 순서 판별: 진입점 첫 워드가 LB 명령(0x0040|addr[21:16])이어야 함
        bool swap = false;
        if (words.TryGetValue(F2808.EntryPoint, out ushort ep) && !IsLongBranch(ep))
        {
            ushort swapped = (ushort)((ep << 8) | (ep >> 8));
            if (IsLongBranch(swapped)) swap = true;
        }
        if (swap)
            foreach (uint k in words.Keys.ToArray()) words[k] = (ushort)((words[k] << 8) | (words[k] >> 8));
        return new FirmwareImage(words, ImageFormat.IntelHex, path, swap);
    }

    /// <summary>C28x LB 22비트 절대 분기 첫 워드: 0x0040 | addr[21:16]</summary>
    public static bool IsLongBranch(ushort w) => (w & 0xFFC0) == 0x0040;

    // ───────────── 검사 ─────────────

    public IReadOnlyList<ImageIssue> Validate()
    {
        var issues = new List<ImageIssue>();
        uint[] outside = _words.Keys.Where(a => !F2808.InFlash(a)).Take(3).ToArray();
        if (outside.Length > 0)
            issues.Add(new ImageIssue(true,
                $"플래시 밖 주소 포함 ({string.Join(", ", outside.Select(a => $"0x{a:X6}"))}), 링커 cmd에서 RAM과 OTP 섹션 제외 필요"));
        // 진입점 값이 이상하면 경고만 하고 파일 그대로 씀. 진입점이 없는데 섹터 A를 쓰면 부트로더의 진입점이 지워지므로 막음
        ushort? e0 = WordAt(F2808.EntryPoint), e1 = WordAt(F2808.EntryPoint + 1);
        if (KeepsBootloader)
            issues.Add(new ImageIssue(false, $"진입점(0x3F7FF6, codestart) 없음, 부트로더용으로 보고 쓰는 섹터({UsedSectorText})만 지우기"));
        else if (e0 is null || e1 is null)
            issues.Add(new ImageIssue(true, "진입점(0x3F7FF6, codestart) 없이 섹터 A 사용, 쓰면 부트로더가 지워져 장치 시작 불가"));
        else if (!IsLongBranch(e0.Value))
            issues.Add(new ImageIssue(false,
                $"진입점(0x3F7FF6) 값 0x{e0:X4} 0x{e1:X4}이 분기 명령(LB)이 아님, 쓰면 장치 시작 불가 가능성 있음 (DSP280x_CodeStartBranch.asm 확인)"));
        else
        {
            uint target = ((uint)(e0.Value & 0x3F) << 16) | e1.Value;
            if (F2808.InFlash(target) && WordAt(target) is null or 0xFFFF)
                issues.Add(new ImageIssue(false, $"진입점이 가리키는 주소(0x{target:X6})에 코드 없음, 쓰면 장치 시작 불가 가능성 있음"));
            else if (!F2808.InFlash(target) && WordAt(target) is null)
                issues.Add(new ImageIssue(false, $"진입점이 플래시 밖(0x{target:X6})으로 분기, 의도한 구성인지 확인"));
        }
        if (Format == ImageFormat.IntelHex && (e0 is null || !IsLongBranch(e0.Value)))
            issues.Add(new ImageIssue(false, "Intel HEX의 바이트 순서 확인 불가, .out 사용 권장"));
        for (uint a = F2808.CsmPwlStart; a <= F2808.CsmPwlEnd; a++)
        {
            ushort? v = WordAt(a);
            if (v is null or 0xFFFF) continue;
            issues.Add(new ImageIssue(true,
                v == 0 ? "CSM 암호 영역(0x3F7FF8~)에 0x0000 포함, 쓰면 장치 영구 잠김"
                       : "CSM 암호 영역(0x3F7FF8~)이 0xFFFF가 아님, CSM 암호가 있는 펌웨어는 사용 불가"));
            break;
        }
        if (Skipped.Count > 0)
            issues.Add(new ImageIssue(false, $"플래시 밖 섹션 {Skipped.Count}개 제외: {string.Join(", ", Skipped.Take(3))}{(Skipped.Count > 3 ? " …" : "")}"));
        if (!issues.Any(i => i.IsError) && !KeepsBootloader && UsedSectors.Count < 4)
            issues.Add(new ImageIssue(false, $"펌웨어 미사용 섹터도 지우기 (사용 섹터: {UsedSectorText})"));
        return issues;
    }

    /// <summary>읽은 뒤 디스크의 파일이 다른 내용으로 바뀌었는지. 없어졌거나 빌드 중이라 읽을 수 없어도 바뀐 것으로 봄</summary>
    public bool ChangedOnDisk((DateTime WrittenUtc, long Length) stamp)
    {
        try
        {
            var fi = new FileInfo(Path);
            if (!fi.Exists) return true;
            return (fi.LastWriteTimeUtc, fi.Length) != stamp && Load(Path).Crc32 != Crc32;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            return true;
        }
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

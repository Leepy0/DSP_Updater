using System.Buffers.Binary;
using System.Text;

namespace DspUpdater.Core;

/// <summary>.out에서 읽은 적재 구역 하나 (워드 주소, 워드 데이터)</summary>
public sealed record LoadSection(string Name, uint Address, ushort[] Words);

/// <summary>
/// TI 링커 출력(.out) 읽기. COFF2(SPRAAO8, C2800 대상 0x009D)와 C28x EABI ELF(e_machine 141)를 지원.
/// 주소는 16비트 워드 단위. COFF 섹션 크기도 워드 단위(C2800), 원시 데이터는 리틀 엔디언 워드.
/// </summary>
public static class ObjectFile
{
    public const ushort CoffVersion2 = 0x00C2;
    public const ushort CoffTargetC2800 = 0x009D;
    public const ushort ElfMachineC2000 = 141;

    // COFF 섹션 플래그
    private const uint StypDsect = 0x1, StypNoload = 0x2, StypCopy = 0x10, StypBss = 0x80;

    public static bool IsCoff(ReadOnlySpan<byte> d) => d.Length >= 22 && BinaryPrimitives.ReadUInt16LittleEndian(d) == CoffVersion2;

    public static bool IsElf(ReadOnlySpan<byte> d) => d.Length >= 52 && d[0] == 0x7F && d[1] == (byte)'E' && d[2] == (byte)'L' && d[3] == (byte)'F';

    public static (IReadOnlyList<LoadSection> Sections, uint Entry, string Kind) Read(byte[] data)
    {
        try
        {
            if (IsCoff(data)) return ReadCoff(data);
            if (IsElf(data)) return ReadElf(data);
        }
        catch (Exception ex) when (ex is ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException(".out 파일이 손상됨, CCS에서 다시 빌드", ex);
        }
        throw new InvalidDataException("TI 링커가 만든 .out이 아님, CCS의 Debug나 Release 폴더에서 선택");
    }

    private static (IReadOnlyList<LoadSection>, uint, string) ReadCoff(byte[] d)
    {
        if (d.Length < 22) throw new InvalidDataException(".out 파일 잘림 (파일 머리)");
        ushort nsec = U16(d, 2);
        ushort optSize = U16(d, 16);
        ushort flags = U16(d, 18);
        ushort target = U16(d, 20);
        uint symPtr = U32(d, 8), nsym = U32(d, 12);
        if (target != CoffTargetC2800)
            throw new InvalidDataException($"C28x용 .out 아님 (대상 ID 0x{target:X4}), F2808 프로젝트에서 빌드한 파일인지 확인");
        if ((flags & 0x0200) != 0) throw new InvalidDataException("빅 엔디언 COFF 미지원");
        if ((flags & 0x0002) == 0) throw new InvalidDataException("링크 전 오브젝트 파일, 링커가 만든 .out 선택");

        if (22 + optSize > d.Length) throw new InvalidDataException(".out 파일 잘림 (선택 머리)");
        uint entry = 0;
        if (optSize >= 28) entry = U32(d, 22 + 16);

        long strTab = symPtr == 0 ? -1 : (long)symPtr + nsym * 18L;
        int hdr = 22 + optSize;
        var list = new List<LoadSection>();
        for (int i = 0; i < nsec; i++)
        {
            int h = hdr + i * 48;
            if (h + 48 > d.Length) throw new InvalidDataException(".out 파일 잘림 (섹션 헤더)");
            string name = CoffName(d, h, strTab);
            // 헤더의 첫 주소(+8, physical)는 실행 주소, 둘째(+12, virtual)는 적재 주소. 보통 같지만
            // LOAD = FLASH, RUN = RAM 섹션(ramfuncs)은 다름: 플래시에는 적재 주소에 써야 앱이 부팅 때 RAM으로 복사함
            uint load = U32(d, h + 12);
            uint sizeWords = U32(d, h + 16);
            uint raw = U32(d, h + 20);
            uint sflags = U32(d, h + 40);
            if (sizeWords == 0 || raw == 0) continue;
            if ((sflags & (StypDsect | StypNoload | StypCopy | StypBss)) != 0) continue;
            long bytes = sizeWords * 2L;
            if (raw + bytes > d.Length || bytes > int.MaxValue) throw new InvalidDataException($".out 파일 잘림 (섹션 {name})");
            list.Add(new LoadSection(name, load, Words(d, (int)raw, (int)sizeWords)));
        }
        return (list, entry, "COFF");
    }

    private static string CoffName(byte[] d, int h, long strTab)
    {
        if (U32(d, h) == 0 && strTab >= 0)
        {
            long off = strTab + U32(d, h + 4);
            if (off >= 0 && off < d.Length)
            {
                int end = (int)off;
                while (end < d.Length && d[end] != 0) end++;
                return Encoding.ASCII.GetString(d, (int)off, end - (int)off);
            }
        }
        int n = 0;
        while (n < 8 && h + n < d.Length && d[h + n] != 0) n++;
        return Encoding.ASCII.GetString(d, h, n);
    }

    private static (IReadOnlyList<LoadSection>, uint, string) ReadElf(byte[] d)
    {
        if (d[4] != 1) throw new InvalidDataException("64비트 ELF 미지원");
        if (d[5] != 1) throw new InvalidDataException("빅 엔디언 ELF 미지원");
        ushort machine = U16(d, 18);
        if (machine != ElfMachineC2000)
            throw new InvalidDataException($"C28x용 .out 아님 (ELF machine {machine}), F2808 프로젝트에서 빌드한 파일인지 확인");
        if (U16(d, 16) != 2) throw new InvalidDataException("실행 파일(ET_EXEC)이 아님, 링커가 만든 .out 선택");
        uint entry = U32(d, 24);
        uint phoff = U32(d, 28);
        ushort phentsize = U16(d, 42), phnum = U16(d, 44);
        var list = new List<LoadSection>();
        for (int i = 0; i < phnum; i++)
        {
            long p = phoff + (long)i * phentsize;
            if (p + 32 > d.Length || phentsize < 32) throw new InvalidDataException(".out 파일 잘림 (프로그램 헤더)");
            uint type = U32(d, (int)p), off = U32(d, (int)p + 4), paddr = U32(d, (int)p + 12), filesz = U32(d, (int)p + 16);
            if (type != 1 || filesz == 0) continue;     // PT_LOAD, 초기화 데이터만
            if (off + (long)filesz > d.Length) throw new InvalidDataException(".out 파일 잘림 (세그먼트)");
            list.Add(new LoadSection($"seg{i}", paddr, Words(d, (int)off, (int)(filesz / 2))));
        }
        return (list, entry, "ELF");
    }

    private static ushort[] Words(byte[] d, int off, int count)
    {
        var w = new ushort[count];
        for (int i = 0; i < count; i++) w[i] = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off + 2 * i));
        return w;
    }

    private static ushort U16(byte[] d, int o) => BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(o));
    private static uint U32(byte[] d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));

    /// <summary>테스트용: 섹션 목록으로 최소 COFF2 실행 파일을 만든다. runAddress: 실행 주소가 적재 주소와 다른 섹션</summary>
    public static byte[] BuildCoff(IEnumerable<(string Name, uint Address, ushort[] Words, uint Flags)> sections, uint entry,
                                   IReadOnlyDictionary<string, uint>? runAddress = null)
    {
        var secs = sections.ToList();
        int hdr = 22 + 28;
        int dataStart = hdr + secs.Count * 48;
        var ms = new MemoryStream();
        var bw = new BinaryWriter(ms);
        bw.Write(CoffVersion2); bw.Write((ushort)secs.Count); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write((ushort)28); bw.Write((ushort)0x0102); bw.Write(CoffTargetC2800);
        bw.Write((ushort)0x0108); bw.Write((ushort)0); bw.Write(0); bw.Write(0); bw.Write(0);
        bw.Write(entry); bw.Write(0); bw.Write(0);
        int raw = dataStart;
        foreach (var s in secs)
        {
            var name = new byte[8];
            Encoding.ASCII.GetBytes(s.Name, 0, Math.Min(8, s.Name.Length), name, 0);
            bw.Write(name); bw.Write(runAddress?.GetValueOrDefault(s.Name, s.Address) ?? s.Address); bw.Write(s.Address); bw.Write((uint)s.Words.Length);
            bool hasData = (s.Flags & StypBss) == 0 && s.Words.Length > 0;
            bw.Write(hasData ? (uint)raw : 0u); bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
            bw.Write(s.Flags); bw.Write((ushort)0); bw.Write((ushort)0);
            if (hasData) raw += s.Words.Length * 2;
        }
        foreach (var s in secs)
            if ((s.Flags & StypBss) == 0)
                foreach (ushort w in s.Words) bw.Write(w);
        return ms.ToArray();
    }
}

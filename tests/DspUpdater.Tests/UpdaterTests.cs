using System.Text;
using DspUpdater.Core;

namespace DspUpdater.Tests;

public class CrcTests
{
    [Fact]
    public void Crc16_CcittFalse_CheckValue() =>
        Assert.Equal(0x29B1, Crc.Crc16(Encoding.ASCII.GetBytes("123456789")));

    [Fact]
    public void Crc32_Words_MatchesByteCrc()
    {
        // "12345678"을 하위 바이트 먼저 워드로 → 표준 CRC32("12345678") = 0x9AE0DAAF
        byte[] b = Encoding.ASCII.GetBytes("12345678");
        ushort[] w = Enumerable.Range(0, 4).Select(i => (ushort)(b[2 * i] | (b[2 * i + 1] << 8))).ToArray();
        Assert.Equal(0x9AE0DAAFu, Crc.Crc32Words(w));
    }
}

public class ClockTests
{
    [Fact]
    public void Pll_20MHz_Gives100MHz() => Assert.Equal(10, F2808.PllDiv(20, 100));

    [Theory]
    [InlineData(115200, 108)]
    [InlineData(230400, 53)]
    [InlineData(460800, 26)]
    [InlineData(625000, 19)]
    public void Brr_At100MHz(int baud, int brr)
    {
        var (b, _, err) = F2808.Brr(100e6, baud);
        Assert.Equal(brr, b);
        Assert.True(Math.Abs(err) < 1);
    }
}

public class ImageTests
{
    [Fact]
    public void BootTable_RoundTrip()
    {
        var bt = new BootTable(0x3F7FF6, new[] { new Block(0x8000, new ushort[] { 1, 2, 3 }), new Block(0x3E8000, new ushort[] { 0xABCD }) });
        byte[] s = bt.ToStream();
        Assert.Equal(0xAA, s[0]);
        Assert.Equal(0x08, s[1]);
        BootTable back = BootTable.Parse(s);
        Assert.Equal(bt.Entry, back.Entry);
        Assert.Equal(2, back.Blocks.Count);
        Assert.Equal(new ushort[] { 1, 2, 3 }, back.Blocks[0].Words);
    }

    [Fact]
    public void BootTable_Ascii()
    {
        var bt = new BootTable(0x8000, new[] { new Block(0x8000, new ushort[] { 0x1234 }) });
        string ascii = "\u0002 $A0000,\r\n" + string.Join(" ", bt.ToStream().Select(b => b.ToString("X2"))) + "\r\n\u0003";
        FirmwareImage img = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(ascii));
        Assert.Equal(ImageFormat.BootTableAscii, img.Format);
        Assert.Equal((ushort)0x1234, img.WordAt(0x8000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntelHex_WordAddress_DetectsByteOrder(bool lsbFirst)
    {
        var words = new SortedDictionary<uint, ushort> { [0x3E8000] = 0x1234, [0x3E8001] = 0x5678, [0x3F7FF6] = 0x007E, [0x3F7FF7] = 0x8000 };
        string hex = TestImages.IntelHex(words, lsbFirst);
        FirmwareImage img = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(hex));
        Assert.Equal(lsbFirst, img.ByteSwapped);
        Assert.Equal((ushort)0x1234, img.WordAt(0x3E8000));
        Assert.Equal((ushort)0x007E, img.WordAt(0x3F7FF6));
        Assert.DoesNotContain(img.Validate(), i => i.IsError);
    }

    [Fact]
    public void CoffOut_LoadsFlashSectionsAndSkipsRamBssDsect()
    {
        byte[] coff = ObjectFile.BuildCoff(new (string, uint, ushort[], uint)[]
        {
            (".text", 0x3E8000, new ushort[] { 0x1111, 0x2222, 0x3333 }, 0x20),
            ("codestart", 0x3F7FF6, new ushort[] { 0x007E, 0x8000 }, 0x20),
            (".ebss", 0x8000, new ushort[16], 0x80),                     // BSS: 데이터 없음
            (".reset", 0x3FFFC0, new ushort[] { 0, 0 }, 0x01),            // DSECT
            ("ramdata", 0x9000, new ushort[] { 0xAAAA }, 0x40),           // 플래시 밖 → 건너뜀
            ("csm_rsvd", 0x3F7F80, new ushort[] { 0, 0 }, 0x40),
        }, 0x3F7FF6);
        FirmwareImage img = FirmwareImage.FromBytes(coff, "app.out");
        Assert.Equal(ImageFormat.CoffOut, img.Format);
        Assert.Equal((ushort)0x2222, img.WordAt(0x3E8001));
        Assert.Equal((ushort)0x007E, img.WordAt(0x3F7FF6));
        Assert.Null(img.WordAt(0x9000));
        Assert.Null(img.WordAt(0x3FFFC0));
        Assert.Single(img.Skipped);
        Assert.Equal(3 + 2 + 2, img.WordCount);
        Assert.DoesNotContain(img.Validate(), i => i.IsError);
    }

    [Fact]
    public void CoffOut_WritesRamfuncsAtLoadAddress()
    {
        // LOAD = FLASH, RUN = RAML0 (InitFlash): 빠지면 앱이 부팅 때 빈 플래시(0xFFFF)를 RAM으로 복사해 실행함
        FirmwareImage img = FirmwareImage.FromBytes(TestImages.CoffWithRamfuncs());
        Assert.Equal((ushort)0x7622, img.WordAt(0x3F0360));
        Assert.Equal((ushort)0x0006, img.WordAt(0x3F0362));
        Assert.Null(img.WordAt(0x8000));
        Assert.Empty(img.Skipped);
        Assert.DoesNotContain(img.Validate(), i => i.IsError);
    }

    [Fact]
    public void CoffOut_RejectsOtherTarget()
    {
        byte[] coff = ObjectFile.BuildCoff(new (string, uint, ushort[], uint)[] { (".text", 0x3E8000, new ushort[] { 1 }, 0x20) }, 0);
        coff[20] = 0x99;   // C6000
        Assert.Throws<InvalidDataException>(() => FirmwareImage.FromBytes(coff));
    }

    [Fact]
    public void Validate_RejectsCsmZero_WarnsMissingEntry()
    {
        var words = new SortedDictionary<uint, ushort> { [0x3E8000] = 1, [0x3F7FF8] = 0 };
        FirmwareImage img = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(TestImages.IntelHex(words, false)));
        var issues = img.Validate();
        Assert.Contains("CSM", Assert.Single(issues, i => i.IsError).Message);
        Assert.Contains(issues, i => !i.IsError && i.Message.Contains("codestart"));
    }
}

public class BuiltLoaderTests
{
    /// <summary>CI가 빌드해 커밋한 firmware/bin 로더: 부트 테이블 · 설정 블록 매직 (PC가 패치하는 주소)</summary>
    [Fact]
    public void CommittedLoaders_HaveConfigBlocks()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "firmware", "bin", "kernel.bin"))) dir = Path.GetDirectoryName(dir);
        if (dir == null) return;     // 아직 빌드 전
        string bin = Path.Combine(dir, "firmware", "bin");
        LoaderSet set = LoaderSet.FromBytes(File.ReadAllBytes(Path.Combine(bin, "stage1.bin")),
                                            File.ReadAllBytes(Path.Combine(bin, "kernel.bin")), "test");
        Assert.Equal(F2808.Stage1ConfigMagic, set.Stage1.WordAt(F2808.Stage1ConfigAddr));
        Assert.Equal(F2808.KernelConfigMagic, set.Kernel.WordAt(F2808.KernelConfigAddr));
        Assert.True(set.Stage1.Blocks.All(b => b.Address >= 0xB800 && b.Address + b.Words.Length <= 0xC000));
        Assert.True(set.Kernel.Blocks.All(b => b.Address >= 0x8000 && b.Address + b.Words.Length <= 0xB800));
    }
}

public class SessionTests
{
    private static (SimulatedDevice Dev, UpdateSession Session, FirmwareImage Image) Make(UpdateOptions opt, int imageWords = 0x10000)
    {
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage image = TestImages.App(imageWords);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry, opt.OscMHz, opt.RomBaud);
        return (dev, new UpdateSession(dev, loaders, image, opt), image);
    }

    private static void AssertFlashMatches(SimulatedDevice dev, FirmwareImage image)
    {
        for (uint a = F2808.FlashStart; a <= F2808.FlashEnd; a++)
        {
            ushort expected = image.WordAt(a) ?? 0xFFFF;
            Assert.True(expected == dev.Flash[a - F2808.FlashStart], $"0x{a:X6}: 기대 0x{expected:X4}, 실제 0x{dev.Flash[a - F2808.FlashStart]:X4}");
        }
    }

    [Fact]
    public void FullUpdate_115200()
    {
        var (dev, s, img) = Make(new UpdateOptions());
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(115200, r.Baud);
        Assert.Equal(4, dev.EraseCount);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void RamfuncsMissingOnDevice_IsRewritten()
    {
        // v0.9.1까지는 ramfuncs를 빼고 썼음: 같은 .out으로 다시 업데이트하면 '이미 같은 펌웨어'로 넘어가지 않고 채워야 함
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage image = FirmwareImage.FromBytes(TestImages.CoffWithRamfuncs());
        var opt = new UpdateOptions();
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry, opt.OscMHz, opt.RomBaud);
        for (uint a = F2808.FlashStart; a <= F2808.FlashEnd; a++)
            dev.Flash[a - F2808.FlashStart] = a is >= 0x3F0360 and <= 0x3F0362 ? (ushort)0xFFFF : image.WordAt(a) ?? 0xFFFF;
        UpdateResult r = new UpdateSession(dev, loaders, image, opt).Run(CancellationToken.None);
        Assert.False(r.Unchanged);
        Assert.Contains('B', r.ErasedSectors!);
        AssertFlashMatches(dev, image);
    }

    [Fact]
    public void FullUpdate_460800_WithDroppedResponses()
    {
        var (dev, s, img) = Make(new UpdateOptions { TargetBaud = 460800 });
        dev.DropEveryNthResponse = 7;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(460800, r.Baud);
        Assert.True(r.Retries > 0);
        AssertFlashMatches(dev, img);
    }

    private static ushort[] Eeprom(short type, short id, bool goodSum = true)
    {
        var e = Enumerable.Repeat((ushort)0xFFFF, 256).ToArray();
        for (int i = 1; i < 46; i++) e[i] = (ushort)(i * 3);
        e[25] = (ushort)id;
        e[26] = (ushort)type;
        short sum = 0;
        unchecked { for (int i = 1; i < 46; i++) sum += (short)e[i]; }
        e[0] = (ushort)(goodSum ? sum : sum + 1);
        return e;
    }

    [Fact]
    public void ReadsAgvTypeAndIdFromEeprom()
    {
        var (dev, s, img) = Make(new UpdateOptions());
        dev.Eeprom = Eeprom(181, 3);
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.NotNull(r.Agv);
        Assert.Equal(181, r.Agv!.Type);
        Assert.Equal(3, r.Agv.Id);
        Assert.True(r.Agv.ChecksumOk);
        Assert.Equal("AGV TYPE 181 · ID 3", r.Agv.Text);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void AgvChecksumMismatch_StillUpdates()
    {
        var (dev, s, img) = Make(new UpdateOptions());
        dev.Eeprom = Eeprom(83, 12, goodSum: false);
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.False(r.Agv!.ChecksumOk);
        Assert.Contains("체크섬 불일치", r.Agv.Text);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void OldKernelWithoutEeRead_StillUpdates()
    {
        var (dev, s, img) = Make(new UpdateOptions());
        dev.Eeprom = null;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Null(r.Agv);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void BlankEeprom_IsReported()
    {
        var a = AgvIdentity.Parse(Enumerable.Repeat((ushort)0xFFFF, 46).ToArray());
        Assert.True(a.Blank);
        Assert.False(a.ChecksumOk);
    }

    [Fact]
    public void FallsBackWhenTransceiverTooSlow()
    {
        var (dev, s, img) = Make(new UpdateOptions { TargetBaud = 460800 });
        dev.MaxBaud = 250000;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(115200, r.Baud);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void SkipsBlankBlocks()
    {
        var (dev, s, img) = Make(new UpdateOptions(), imageWords: 0x3000);
        s.Run(CancellationToken.None);
        Assert.True(dev.ProgramCount < 0x10000 / 512);
        AssertFlashMatches(dev, img);
    }

    [Fact]
    public void Cancel_StopsBeforeDevice()
    {
        var (_, s, _) = Make(new UpdateOptions());
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(cts.Token));
        Assert.False(s.FlashTouched);
    }

    [Fact]
    public void KernelConfig_PatchedWithSysclk()
    {
        var (dev, s, _) = Make(new UpdateOptions());
        s.Run(CancellationToken.None);
        Assert.Equal(F2808.KernelConfigMagic, dev.Ram(F2808.KernelConfigAddr));
        Assert.Equal((ushort)(100000 & 0xFFFF), dev.Ram(F2808.KernelConfigAddr + 1));
        Assert.Equal((ushort)(100000 >> 16), dev.Ram(F2808.KernelConfigAddr + 2));
    }
}

internal static class TestImages
{
    /// <summary>플래시에 적재하고 RAM에서 실행하는 ramfuncs가 있는 .out (AGV 앱과 같은 배치)</summary>
    public static byte[] CoffWithRamfuncs() => ObjectFile.BuildCoff(
    [
        (".text", 0x3E8000, new ushort[] { 0x1111, 0x2222, 0x3333 }, 0x20),
        ("ramfuncs", 0x3F0360, new ushort[] { 0x7622, 0x8F00, 0x0006 }, 0x20),
        ("codestart", 0x3F7FF6, new ushort[] { 0x007E, 0x8000 }, 0x20),
    ], 0x3F7FF6, new Dictionary<string, uint> { ["ramfuncs"] = 0x8000 });

    public static LoaderSet Loaders()
    {
        var cfg = new ushort[64];
        cfg[0] = F2808.Stage1ConfigMagic;
        var stage1 = new BootTable(F2808.Stage1ConfigAddr + 0x40, new[]
        {
            new Block(F2808.Stage1ConfigAddr, cfg),
            new Block(F2808.Stage1ConfigAddr + 0x40, Enumerable.Range(0, 300).Select(i => (ushort)(i * 7)).ToArray()),
        });
        var kernel = new BootTable(0x8000, new[]
        {
            new Block(0x8000, Enumerable.Range(0, 3000).Select(i => i == 0 ? F2808.KernelConfigMagic : (ushort)(i * 13)).ToArray()),
            new Block(0xA000, Enumerable.Range(0, 1200).Select(i => (ushort)i).ToArray()),
        });
        return new LoaderSet(BootTable.Parse(stage1.ToStream()), BootTable.Parse(kernel.ToStream()), "test");
    }

    /// <summary>플래시 앞쪽부터 words개 + 진입점, 일부 0xFFFF 구간 포함</summary>
    public static FirmwareImage App(int words)
    {
        var rnd = new Random(42);
        var map = new SortedDictionary<uint, ushort>();
        for (uint i = 0; i < words && F2808.FlashStart + i < F2808.EntryPoint; i++)
            map[F2808.FlashStart + i] = (i / 512) % 5 == 3 ? (ushort)0xFFFF : (ushort)rnd.Next(0, 0xFFFF);
        map[F2808.EntryPoint] = 0x007E;
        map[F2808.EntryPoint + 1] = 0x8000;
        return FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(IntelHex(map, false)));
    }

    /// <summary>hex2000 -i -romwidth 16 모양: 워드 주소, 레코드당 8워드</summary>
    public static string IntelHex(SortedDictionary<uint, ushort> words, bool lsbFirst)
    {
        var sb = new StringBuilder();
        uint upper = uint.MaxValue;
        var list = words.ToList();
        int i = 0;
        while (i < list.Count)
        {
            uint start = list[i].Key;
            var chunk = new List<ushort>();
            while (i < list.Count && chunk.Count < 8 && list[i].Key == start + (uint)chunk.Count && (list[i].Key >> 16) == (start >> 16))
                chunk.Add(list[i++].Value);
            if (start >> 16 != upper)
            {
                upper = start >> 16;
                Line(sb, 0, 4, new[] { (byte)(upper >> 8), (byte)upper });
            }
            var data = chunk.SelectMany(w => lsbFirst ? new[] { (byte)w, (byte)(w >> 8) } : new[] { (byte)(w >> 8), (byte)w }).ToArray();
            Line(sb, (ushort)start, 0, data);
        }
        Line(sb, 0, 1, Array.Empty<byte>());
        return sb.ToString();
    }

    private static void Line(StringBuilder sb, ushort addr, byte type, byte[] data)
    {
        var rec = new List<byte> { (byte)data.Length, (byte)(addr >> 8), (byte)addr, type };
        rec.AddRange(data);
        byte sum = 0;
        foreach (byte b in rec) sum += b;
        rec.Add((byte)(0x100 - sum));
        sb.Append(':').Append(Convert.ToHexString(rec.ToArray())).Append("\r\n");
    }
}

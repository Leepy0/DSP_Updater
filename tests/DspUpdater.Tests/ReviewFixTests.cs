using System.Text;
using DspUpdater.Core;

namespace DspUpdater.Tests;

public sealed class LogWriterTests : IDisposable
{
    private const string Header = "time,port,file,crc32,result,seconds";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dspu-" + Guid.NewGuid().ToString("N"));

    public LogWriterTests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    private string Csv => Path.Combine(_dir, "history.csv");
    private LogWriter Open() => new(_dir, "history.csv", Header, retryMs: 20);
    private string[] Spills => Directory.GetFiles(_dir, "history-pending-*");
    private FileStream Lock() => new(Csv, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static void WaitFor(Func<bool> ok)
    {
        for (int i = 0; i < 500 && !ok(); i++) Thread.Sleep(10);
        Assert.True(ok());
    }

    [Fact]
    public void LockedCsv_DoesNotBlockCaller_AndIsWrittenLater()
    {
        using LogWriter w = Open();
        using (Lock())
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 20; i++) w.AppendCsv($"line{i}");
            w.Append(Path.Combine(_dir, "day.log"), "log");
            Assert.True(sw.ElapsedMilliseconds < 1000);
            WaitFor(() => w.CsvBlocked == 20 && Spills.Length == 1);
            WaitFor(() => File.Exists(Path.Combine(_dir, "day.log")));
            Assert.Equal(21, w.ReadCsv().Count);        // 잠겨 있어도 화면에는 모두 보임
        }
        WaitFor(() => w.CsvBlocked == 0 && Spills.Length == 0);
        Assert.Equal(new[] { Header }.Concat(Enumerable.Range(0, 20).Select(i => $"line{i}")), File.ReadAllLines(Csv));
        Assert.Equal(21, w.ReadCsv().Count);
    }

    [Fact]
    public void ClosedWhileLocked_NextRunMergesOnce()
    {
        File.WriteAllText(Csv, Header + "\r\nold\r\n", Encoding.UTF8);
        using (Lock())
        {
            LogWriter w = Open();
            w.AppendCsv("a");
            w.AppendCsv("b");
            Assert.False(w.Flush());
            Assert.True(w.CsvSafe);
            using (LogWriter other = Open()) Assert.DoesNotContain("a", other.ReadCsv());     // 켜져 있는 창의 보관 기록은 가져가지 않음
            w.Dispose();
        }
        Assert.Single(Spills);
        using (Open()) { }
        using (Open()) { }
        Assert.Equal([Header, "old", "a", "b"], File.ReadAllLines(Csv));
        Assert.Empty(Spills);
    }

    [Fact]
    public void OldHeader_IsUpgraded_AndLinesKept()
    {
        File.WriteAllText(Csv, "time,port\r\nold\r\n", Encoding.UTF8);
        using (LogWriter w = Open()) w.AppendCsv("new");
        Assert.Equal([Header, "old", "new"], File.ReadAllLines(Csv));
    }

    [Fact]
    public void RunMarker_LeftOnlyWhenNotFinished()
    {
        const string line = "2026-12-30 10:00:00,COM3,a.out,0x1,fail,0.0";
        var got = new List<string>();
        var m = new RunMarker(_dir, line);
        RunMarker.TakeLeftovers(_dir, got.Add);
        Assert.Empty(got);                              // 작업 중인 다른 창
        string path = Directory.GetFiles(_dir, "running-*").Single();
        string copy;
        using (var rd = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))) copy = rd.ReadToEnd();
        m.Dispose();
        RunMarker.TakeLeftovers(_dir, got.Add);
        Assert.Empty(got);                              // 정상으로 끝남
        File.WriteAllText(path, copy);                  // 지우기 전에 PC가 꺼짐
        File.WriteAllText(path.Replace("running-", "running-x"), new string('\0', 40));
        RunMarker.TakeLeftovers(_dir, got.Add);
        RunMarker.TakeLeftovers(_dir, got.Add);
        Assert.Equal([line], got);
        Assert.Empty(Directory.GetFiles(_dir, "running-*"));
    }
}

public class DoneSummaryTests
{
    private static DoneRecord R(int minute, int? type, int? id, uint crc, string result = "ok", string detail = "erased ABCD", bool sum = true) =>
        new(new DateTime(2026, 12, 30, 9, minute, 0), type, id, crc, result, detail, 20, sum);

    [Fact]
    public void ErasedAfterSuccess_IsNotDone()
    {
        DoneSummary s = DoneList.Summarize([
            R(1, 181, 3, 1), R(2, 181, 3, 2, "fail", "flash erased; Program: 통신 끊김"),
            R(3, 181, 3, 2, "fail", "WaitDevice: 응답 없음"), R(4, 181, 3, 0, "ok", "params only; 파라미터 1개 변경: DRS 30에서 35"),
            R(1, 181, 4, 1), R(2, 181, 4, 1, "cancel", "flash erased"), R(3, 181, 4, 1)], 1, []);
        Assert.Equal([4], s.Rows.Select(r => r.Id));
        Assert.Equal([3], s.Erased.Select(r => r.Id));
        Assert.Empty(s.Remaining);
    }

    [Fact]
    public void ParamFailureAfterErase_MeansFirmwareIsBack()
    {
        Assert.Empty(DoneList.ErasedNow([R(1, 181, 3, 1, "cancel", "flash erased"), R(2, 181, 3, 1, "fail", "erased ABCD; params failed: 응답 없음")]));
        Assert.Single(DoneList.ErasedNow([R(1, 181, 3, 1, "cancel", "flash erased"), R(2, 181, 3, 0, "fail", "params only; params failed: x")]));
    }

    [Fact]
    public void Remaining_IsSameTypeWithoutThisFile()
    {
        DoneRecord[] all = [R(1, 181, 3, 1), R(2, 181, 5, 9), R(3, 181, 4, 9), R(4, 83, 6, 9), R(5, 181, 77, 9, sum: false), R(6, 181, 8, 9, "fail", "WaitDevice: x")];
        Assert.Equal([4, 5], DoneList.Summarize(all, 1, []).Remaining.Select(r => r.Id));
        Assert.Empty(DoneList.Summarize(all, 2, []).Remaining);             // TYPE을 모르는 새 파일
        Assert.Equal([3, 4, 5], DoneList.Summarize(all, 2, [181]).Remaining.Select(r => r.Id));
    }

    [Fact]
    public void CountFirmware_SkipsFailuresBeforeConnection()
    {
        string[] lines = ["time,port,file,crc32,result,seconds,baud,detail",
            "t,COM3,a,0x1,fail,0,0,: COM3 열기 실패", "t,COM3,a,0x1,fail,0,0,WaitDevice: 응답 없음", "t,COM3,a,0x1,fail,0,0,LoadKernel: 끊김", "t,COM3,a,0x1,ok,9,0,erased A"];
        Assert.Equal((1, 1), Csv.CountFirmware(lines, 1));
        Assert.Equal("파라미터 미적용: 초기 보드", Csv.ParamNote("erased A; params skipped: 초기 보드"));
        Assert.Equal("파라미터 변경: DRS", Csv.ParamNote("params only; 파라미터 2개 변경: DRS 30에서 35, DRS 35에서 36"));
    }
}

public class ReviewFixTests
{
    [Fact]
    public void Preset_TargetType()
    {
        var p = new ParamPreset(false, new Dictionary<int, short> { [1] = 35 }, 181);
        Assert.Equal("legacy;type=181;1=35", p.ToText());
        Assert.Equal(181, ParamPreset.Parse(p.ToText()).Type);
        Assert.Null(ParamPreset.Parse("legacy;1=35").Type);
        Assert.Single(ParamPreset.Parse("legacy;1=35").Values);
        foreach (string bad in new[] { "legacy;type=1000;1=35", "legacy;type=x;1=35", "legacy;type=1;type=2;1=35" }) Assert.Empty(ParamPreset.Parse(bad).Values);
        AgvIdentity Agv(int type, int id) => new(type, id, true, false);
        Assert.Null(p.SkipReason(Agv(181, 3)));
        Assert.Contains("143", p.SkipReason(Agv(143, 3)));
        Assert.NotNull(p.SkipReason(Agv(-1, -1)));
        Assert.Null((p with { Type = null }).SkipReason(Agv(143, 3)));
        var change = new ParamPreset(false, new Dictionary<int, short> { [26] = 182 }, 181);
        Assert.Null(change.SkipReason(Agv(182, 3)));        // 이미 바꾼 장치에 다시
    }

    [Theory]
    [InlineData(0x3E8000u, false)]
    [InlineData(0x3EA000u, true)]
    public void EntryToEmptyFlash_Warns(uint target, bool warns)
    {
        var w = new SortedDictionary<uint, ushort> { [0x3E8000] = 0x1234, [F2808.EntryPoint] = (ushort)(0x0040 | target >> 16), [F2808.EntryPoint + 1] = (ushort)target };
        var issues = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(TestImages.IntelHex(w, false))).Validate();
        Assert.Equal(warns, issues.Any(i => !i.IsError && i.Message.Contains("코드 없음")));
    }

    [Fact]
    public void ChangedOnDisk()
    {
        string path = Path.GetTempFileName();
        try
        {
            void Save(ushort v, int minute)
            {
                File.WriteAllText(path, TestImages.IntelHex(new SortedDictionary<uint, ushort> { [0x3E8000] = v }, false));
                File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, minute, 0, DateTimeKind.Utc));
            }
            Save(1, 0);
            FirmwareImage img = FirmwareImage.Load(path);
            var stamp = (File.GetLastWriteTimeUtc(path), new FileInfo(path).Length);
            Assert.False(img.ChangedOnDisk(stamp));
            Save(1, 1);
            Assert.False(img.ChangedOnDisk(stamp));     // 같은 내용으로 다시 빌드
            Save(2, 2);
            Assert.True(img.ChangedOnDisk(stamp));
            File.Delete(path);
            Assert.True(img.ChangedOnDisk(stamp));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void BeforeErase_OnceBeforeFlashTouched_AndNotWhenUnchanged()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions());
        int calls = 0;
        s.BeforeErase = () => { calls++; Assert.False(s.FlashTouched); Assert.Equal(0, dev.EraseCount); };
        s.Run(CancellationToken.None);
        Assert.Equal(1, calls);
        UpdateSession again = Sim.Session(Sim.Reboot(dev), img, new UpdateOptions());
        again.BeforeErase = () => calls++;
        again.Run(CancellationToken.None);
        Assert.Equal(1, calls);
    }
}

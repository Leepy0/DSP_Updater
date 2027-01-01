using System.Text;
using DspUpdater.Core;

namespace DspUpdater.Tests;

/// <summary>2027-01 종합 점검에서 고친 것: 구간별 시간 기록, 섹터 한 번에 지우기(시험용), ROM 부트 38,400, 기록 읽기, 알림 소리</summary>
public sealed class ReviewJan2027Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dspu-" + Guid.NewGuid().ToString("N"));

    public ReviewJan2027Tests() => Directory.CreateDirectory(_dir);
    public void Dispose() => Directory.Delete(_dir, true);

    // ───────────── 구간별 시간 ─────────────

    [Fact]
    public void StageTimesText_ListsStagesInOrder_AndSplitsCompareFromErase()
    {
        var times = new Dictionary<UpdateStage, TimeSpan>
        {
            [UpdateStage.Program] = TimeSpan.FromSeconds(2.24),
            [UpdateStage.WaitDevice] = TimeSpan.FromSeconds(3),
            [UpdateStage.LoadStage1] = TimeSpan.FromSeconds(0.52),
            [UpdateStage.Erase] = TimeSpan.FromSeconds(4.8),
        };
        Assert.Equal("장치 대기 3.0초 · 1단 로더 0.5초 · 비교 0.2초 · 지우기 4.6초 · 쓰기 2.2초",
            UpdateSession.StageTimesText(times, TimeSpan.FromSeconds(0.2)));
    }

    [Fact]
    public void Run_LogsStageTimes()
    {
        var logs = new List<string>();
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage image = TestImages.App(0x2000);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry);
        new UpdateSession(dev, loaders, image, new UpdateOptions(), null, (_, m) => logs.Add(m)).Run(CancellationToken.None);
        string line = Assert.Single(logs, l => l.StartsWith("구간별 시간: ", StringComparison.Ordinal));
        foreach (string name in new[] { "장치 대기", "1단 로더", "속도 전환", "커널", "비교", "지우기", "쓰기", "검증", "마무리" })
            Assert.Contains(name, line);
    }

    // ───────────── 섹터 한 번에 지우기 (시험용) ─────────────

    [Fact]
    public void Erase_Default_IsOneCommandPerSector()
    {
        var (dev, session, image) = Sim.Make(new UpdateOptions());
        session.Run(CancellationToken.None);
        Assert.Equal(4, dev.EraseCount);
        Assert.Equal("DCBA", new string(dev.ErasedSectors.ToArray()));
        Sim.AssertFlashMatches(dev, image);
    }

    [Fact]
    public void EraseTogether_ErasesAllSectorsWithOneCommand_EntrySectorLast()
    {
        var (dev, session, image) = Sim.Make(new UpdateOptions { EraseTogether = true });
        UpdateResult r = session.Run(CancellationToken.None);
        Assert.Equal(1, dev.EraseCount);
        Assert.Equal("DCBA", new string(dev.ErasedSectors.ToArray()));     // 장치가 지우는 순서는 같음: 진입점 섹터 A가 마지막
        Assert.Equal("DCBA", new string(r.ErasedSectors!.ToArray()));
        Sim.AssertFlashMatches(dev, image);
    }

    [Fact]
    public void EraseTogether_OnlyChangedSectors()
    {
        // 같은 펌웨어가 든 장치에서 섹터 D만 다르게: D와 진입점 섹터 A만 한 명령으로 지움
        var (dev, session, image) = Sim.Make(new UpdateOptions { EraseTogether = true });
        session.Run(CancellationToken.None);
        SimulatedDevice again = Sim.Reboot(dev);
        again.Flash[0] ^= 0x0001;
        Sim.Session(again, image, new UpdateOptions { EraseTogether = true }).Run(CancellationToken.None);
        Assert.Equal(1, again.EraseCount);
        Assert.Equal("DA", new string(again.ErasedSectors.ToArray()));
        Sim.AssertFlashMatches(again, image);
    }

    // ───────────── ROM 부트 통신 속도 ─────────────

    [Theory]
    [InlineData(20, 38400, true)]
    [InlineData(20, 19200, true)]
    [InlineData(10, 38400, true)]
    [InlineData(30, 38400, true)]
    [InlineData(16, 38400, false)]      // 나눗수 6.5: 어느 쪽으로 잡혀도 7% 안팎
    [InlineData(16, 19200, true)]
    public void RomBaudError_DependsOnCrystal(double oscMHz, int baud, bool usable) =>
        Assert.Equal(usable, Math.Abs(F2808.RomBaudErrorPct(oscMHz, baud)) <= 2.5);

    [Fact]
    public void Run_AtRom38400_Works_AndReportsRomPath()
    {
        var (dev, session, image) = Sim.Make(new UpdateOptions { RomBaud = 38400, TargetBaud = 625000 });
        UpdateResult r = session.Run(CancellationToken.None);
        Assert.True(session.LoadedFromRom);
        Assert.Equal(625000, r.Baud);
        Sim.AssertFlashMatches(dev, image);
    }

    [Fact]
    public void JoinedKernel_IsNotRomPath()
    {
        // 앞 작업의 커널이 돌고 있으면 ROM을 거치지 않음: 낮춘 ROM 속도가 통했다고 보면 안 됨
        var (dev, session, image) = Sim.Make(new UpdateOptions());
        session.Run(CancellationToken.None);
        UpdateSession second = Sim.Session(dev, image, new UpdateOptions());
        second.Run(CancellationToken.None);
        Assert.False(second.LoadedFromRom);
    }

    [Fact]
    public void WaitHints_AreTheTextsTheScreenChecks()
    {
        Assert.Equal("장치 응답 대기 중", UpdateSession.HintWaiting);
        Assert.Equal("응답 없으면 케이블 꽂은 채 장치 전원 껐다 켜기", UpdateSession.HintNoResponse);
        Assert.Equal("업데이트 모드 아님, 케이블 꽂은 채 장치 전원 껐다 켜기", UpdateSession.HintNotBootMode);
    }

    // ───────────── 기록 읽기 ─────────────

    private const string Header = "time,port,file,crc32,result,seconds";
    private string Csv => Path.Combine(_dir, "history.csv");
    private LogWriter Open() => new(_dir, "history.csv", Header, retryMs: 20);

    [Fact]
    public void ReadCsv_ReturnsSameList_WhileNothingChanged()
    {
        File.WriteAllText(Csv, Header + "\r\na\r\nb\r\n", Encoding.UTF8);
        using LogWriter w = Open();
        IReadOnlyList<string> first = w.ReadCsv();
        Assert.Equal(3, first.Count);
        Assert.Same(first, w.ReadCsv());
    }

    [Fact]
    public void ReadCsv_SeesNewLine_BeforeAndAfterItIsWritten()
    {
        File.WriteAllText(Csv, Header + "\r\na\r\n", Encoding.UTF8);
        using LogWriter w = Open();
        IReadOnlyList<string> first = w.ReadCsv();
        w.AppendCsv("b");
        Assert.Equal(new[] { Header, "a", "b" }, w.ReadCsv().Select(l => l.TrimStart('\uFEFF')));
        Assert.True(w.Flush());
        Assert.Equal(new[] { Header, "a", "b" }, w.ReadCsv().Select(l => l.TrimStart('\uFEFF')));
        Assert.Equal(2, first.Count);       // 앞서 돌려준 목록은 그대로
    }

    [Fact]
    public void ReadCsv_SeesChangeMadeByAnotherProgram()
    {
        File.WriteAllText(Csv, Header + "\r\na\r\n", Encoding.UTF8);
        using LogWriter w = Open();
        Assert.Equal(2, w.ReadCsv().Count);
        File.AppendAllText(Csv, "from-excel\r\n", Encoding.UTF8);
        Assert.Contains("from-excel", w.ReadCsv());
    }

    [Fact]
    public void ReadCsv_LockedFile_IsNotRemembered()
    {
        File.WriteAllText(Csv, Header + "\r\na\r\n", Encoding.UTF8);
        using LogWriter w = Open();
        using (new FileStream(Csv, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.DoesNotContain("a", w.ReadCsv());        // 잠겨서 못 읽음
        Assert.Contains("a", w.ReadCsv());                  // 풀리면 크기와 시각이 같아도 다시 읽음
    }

    // ───────────── 알림 소리 ─────────────

    [Fact]
    public void Tone_IsValidPcmWav()
    {
        byte[] wav = Tone.Wav((440, 100), (0, 50), (440, 100));
        int samples = Tone.SampleRate * 100 / 1000 * 2 + Tone.SampleRate * 50 / 1000;
        Assert.Equal("RIFF", Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal("WAVEfmt ", Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(1, BitConverter.ToInt16(wav, 20));                 // PCM
        Assert.Equal(1, BitConverter.ToInt16(wav, 22));                 // 모노
        Assert.Equal(Tone.SampleRate, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal("data", Encoding.ASCII.GetString(wav, 36, 4));
        Assert.Equal(samples * 2, BitConverter.ToInt32(wav, 40));
        Assert.Equal(44 + samples * 2, wav.Length);
        // 쉼은 무음, 음은 소리가 남
        int restAt = 44 + Tone.SampleRate * 100 / 1000 * 2 + 20;
        Assert.Equal(0, BitConverter.ToInt16(wav, restAt));
        Assert.Contains(Enumerable.Range(0, 200), i => Math.Abs(BitConverter.ToInt16(wav, 44 + 400 + i * 2)) > 4000);
    }

    [Fact]
    public void Tones_SuccessAndFailure_DifferInLengthAndCount()
    {
        Assert.True(Tone.Failure().Length > Tone.Success().Length * 2);
    }
}

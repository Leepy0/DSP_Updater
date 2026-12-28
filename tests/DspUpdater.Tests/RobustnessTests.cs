using System.Text;
using DspUpdater.Core;

namespace DspUpdater.Tests;

/// <summary>2차 점검 보완: 섹터 비교 · 대상 확인 · 보율 복귀 · 응답 손실 · 끊김 · 취소 · 파서 · 펌웨어 기준 벡터</summary>
public class SectorSkipTests
{
    [Fact]
    public void SecondRunOnSameDevice_ErasesNothing()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions());
        s.Run(CancellationToken.None);
        int erases = dev.EraseCount, programs = dev.ProgramCount;

        var again = Sim.Reboot(dev);
        UpdateResult r = Sim.Session(again, img, new UpdateOptions()).Run(CancellationToken.None);
        Assert.True(r.Unchanged);
        Assert.Equal(0, again.EraseCount);
        Assert.Equal(0, again.ProgramCount);
        Assert.Equal(0, r.WordsProgrammed);
        Sim.AssertFlashMatches(again, img);
        Assert.True(erases > 0 && programs > 0);
    }

    /// <summary>처음부터 다시 쓰기: 같은 펌웨어여도 네 섹터를 모두 지우고 전부 다시 씀 ('쓰는 섹터만 지우기' 설정이어도)</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RewriteAll_OnSameFirmware_ErasesAndWritesEverything(bool eraseAll)
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions(), imageWords: 0x3000);
        UpdateResult first = s.Run(CancellationToken.None);

        var again = Sim.Reboot(dev);
        var opt = new UpdateOptions { EraseAll = eraseAll, RewriteAll = true };
        UpdateResult r = Sim.Session(again, img, opt).Run(CancellationToken.None);
        Assert.False(r.Unchanged);
        Assert.Equal(['D', 'C', 'B', 'A'], r.ErasedSectors!);
        Assert.Equal(4, again.EraseCount);
        Assert.Equal(first.WordsProgrammed, r.WordsProgrammed);
        Assert.True(r.WordsProgrammed > 0);
        Sim.AssertFlashMatches(again, img);
    }

    [Fact]
    public void OnlyChangedSectorAndSectorA_AreErased()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions());
        s.Run(CancellationToken.None);

        // 섹터 C(0x3EC000~)의 한 워드만 다른 새 펌웨어
        var words = new SortedDictionary<uint, ushort>();
        for (uint a = F2808.FlashStart; a <= F2808.FlashEnd; a++)
            if (img.WordAt(a) is ushort w) words[a] = w;
        words[0x3EC010] = (ushort)~words[0x3EC010];
        FirmwareImage img2 = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(TestImages.IntelHex(words, false)));

        var again = Sim.Reboot(dev);
        UpdateResult r = Sim.Session(again, img2, new UpdateOptions()).Run(CancellationToken.None);
        Assert.Equal(new[] { 'C', 'A' }, again.ErasedSectors);      // 진입점 섹터 A는 마지막
        Assert.Equal(new[] { 'C', 'A' }, r.ErasedSectors);
        Sim.AssertFlashMatches(again, img2);
    }

    [Fact]
    public void EraseOnlyUsedSectors_LeavesOthers()
    {
        var (dev, _, _) = Sim.Make(new UpdateOptions());
        var words = new SortedDictionary<uint, ushort>
        {
            [F2808.FlashStart] = 0x1234,
            [F2808.EntryPoint] = 0x007E,
            [F2808.EntryPoint + 1] = 0x8000,
        };
        FirmwareImage img = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(TestImages.IntelHex(words, false)));
        ushort before = dev.Flash[0x3F0000 - F2808.FlashStart];   // 섹터 B (이미지가 안 씀)
        Sim.Session(dev, img, new UpdateOptions { EraseAll = false }).Run(CancellationToken.None);
        Assert.Equal(new[] { 'D', 'A' }, dev.ErasedSectors);
        Assert.Equal(before, dev.Flash[0x3F0000 - F2808.FlashStart]);
        Assert.Equal(0x1234, dev.Flash[0]);
    }

    [Fact]
    public void Chunks_NeverCrossSectorBoundary()
    {
        var (_, s, _) = Sim.Make(new UpdateOptions());
        foreach (Block c in s.PlanChunks())
        {
            Assert.Equal(F2808.SectorIndex(c.Address), F2808.SectorIndex(c.Address + (uint)c.Words.Length - 1));
            Assert.True(c.Words.Length <= Frame.MaxDataWords);
            Assert.False(c.Address <= F2808.EntryPoint + 1 && c.Address + c.Words.Length > F2808.EntryPoint);
        }
    }
}

public class TargetCheckTests
{
    [Fact]
    public void ConfirmFalse_CancelsBeforeErase()
    {
        var (dev, s, _) = Sim.Make(new UpdateOptions());
        AgvIdentity? seen = null;
        s.ConfirmTarget = a => { seen = a; return false; };
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(CancellationToken.None));
        Assert.False(s.FlashTouched);
        Assert.Equal(0, dev.EraseCount);
        Assert.NotNull(seen);
        Assert.True(seen!.Blank);
    }

    [Fact]
    public void Elapsed_ExcludesConfirmTime()
    {
        var (_, s, _) = Sim.Make(new UpdateOptions());
        s.ConfirmTarget = _ => { Thread.Sleep(1500); return true; };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = s.Run(CancellationToken.None);
        Assert.True(s.ExcludedWait.TotalSeconds >= 1.4, $"제외 {s.ExcludedWait}");
        Assert.True(r.Elapsed <= sw.Elapsed - s.ExcludedWait, $"소요 {r.Elapsed}, 전체 {sw.Elapsed}");
    }

    [Fact]
    public void Reason_Rules()
    {
        var ok = new AgvIdentity(181, 3, ChecksumOk: true, Blank: false);
        Assert.Null(AgvCheck.Reason(ok, []));
        Assert.Null(AgvCheck.Reason(ok, [181, 83]));
        Assert.Contains("TYPE 83", AgvCheck.Reason(ok, [83]));
        // TYPE · ID가 모두 없으면 초기 보드: 묻지 않음. 하나만 없으면 물음
        Assert.Null(AgvCheck.Reason(new AgvIdentity(-1, -1, false, true), []));
        Assert.Null(AgvCheck.Reason(new AgvIdentity(-1, -1, false, true), [181]));
        Assert.Null(AgvCheck.Reason(new AgvIdentity(-1, -1, false, false), [181]));
        Assert.NotNull(AgvCheck.Reason(new AgvIdentity(-1, 3, true, false), [181]));
        Assert.NotNull(AgvCheck.Reason(new AgvIdentity(181, -1, true, false), [181]));
        Assert.Contains("체크섬", AgvCheck.Reason(ok with { ChecksumOk = false }, []));
        Assert.Contains("범위", AgvCheck.Reason(new AgvIdentity(5000, 3, true, false), []));
        Assert.Null(AgvCheck.Reason(null, []));
        Assert.Contains("확인 불가", AgvCheck.Reason(null, [181]));
    }

    [Fact]
    public void AskFirstUse_Rules()
    {
        var ok = new AgvIdentity(181, 3, ChecksumOk: true, Blank: false);
        Assert.True(AgvCheck.AskFirstUse(ok, [], ask: true));
        Assert.False(AgvCheck.AskFirstUse(ok, [], ask: false));
        Assert.False(AgvCheck.AskFirstUse(ok, [181], ask: true));
        Assert.False(AgvCheck.AskFirstUse(new AgvIdentity(-1, -1, false, true), [], ask: true));
        // 꺼도 장치를 알 수 없으면 물음
        Assert.True(AgvCheck.AskFirstUse(null, [], ask: false));
    }
}

public class LinkFaultTests
{
    [Fact]
    public void AsymmetricLink_FallsBackToSafeBaud()
    {
        // PC → 장치는 460800도 되지만 장치 → PC는 250000까지만 (응답만 깨짐)
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        dev.MaxBaudDeviceToPc = 250000;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(115200, r.Baud);
        Assert.True(r.BaudFellBack);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void AllBaudResponsesLost_FallsBack()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        dev.DropResponses[Cmd.Baud] = 100;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(115200, r.Baud);
        Sim.AssertFlashMatches(dev, img);
    }

    [Theory]
    [InlineData(Cmd.Go)]
    [InlineData(Cmd.Erase)]
    [InlineData(Cmd.Program)]
    [InlineData(Cmd.Crc)]
    [InlineData(Cmd.Write)]
    [InlineData(Cmd.EeRead)]
    public void LostResponses_PerCommand_StillCompletes(byte cmd)
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        dev.DropResponses[cmd] = 2;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.True(r.Retries >= 2);
        Assert.Equal(4, dev.EraseCount);       // 같은 seq 재전송은 다시 지우지 않음
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void EraseResponseLostOnEveryRetry_WaitsForKernel_ThenErasesAgain()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions());
        dev.DropResponses[Cmd.Erase] = 4;     // 첫 섹터 ERASE의 첫 전송 + 재전송 3번 모두 응답 없음
        s.Run(CancellationToken.None);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void GarbageBeforeResponses_ReadsThroughWithoutResending()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        dev.GarbageBeforeEveryNthResponse = 3;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(0, r.Retries);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void CablePulledDuringProgram_ThenRerunRecovers()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions());
        dev.UnplugAfterCommands = 40;        // 커널 적재 · 비교 · 지우기 뒤 쓰는 중
        Assert.Throws<IOException>(() => s.Run(CancellationToken.None));
        Assert.True(s.FlashTouched);
        Assert.Equal(UpdateStage.Program, s.Stage);
        Assert.Equal(0xFFFF, dev.Flash[F2808.EntryPoint - F2808.FlashStart]);     // 진입점은 아직 안 씀 → 반쯤 쓴 펌웨어가 시작하지 않음

        var again = Sim.Reboot(dev);
        Sim.Session(again, img, new UpdateOptions()).Run(CancellationToken.None);
        Sim.AssertFlashMatches(again, img);
    }

    [Fact]
    public void CsmLocked_ReportsFriendlyError_AndFlashNotTouchedClaim()
    {
        var (dev, s, _) = Sim.Make(new UpdateOptions());
        dev.CsmLocked = true;
        var ex = Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Contains("CSM", ex.Message);
        Assert.NotNull(ex.Fix);
    }

    [Fact]
    public void NoDevice_TimesOut()
    {
        LoaderSet loaders = TestImages.Loaders();
        var s = new UpdateSession(new SilentLink(), loaders, TestImages.App(0x100), new UpdateOptions { WaitDeviceSeconds = 1 });
        var ex = Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Contains("응답 없음", ex.Message);
        Assert.Contains("케이블", ex.Fix);
        Assert.True(ex.NoResponse);
        Assert.False(s.FlashTouched);
    }

    [Fact]
    public void NoWaitLimit_WaitsUntilCancelled()
    {
        // 장치 응답 없음 · 부트 모드 아닌 응답 모두 스스로 끝내지 않고 취소로만 끝남
        foreach (int? reply in new int?[] { null, 0x00 })
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1.5));
            var s = new UpdateSession(new SilentLink { Reply = reply }, TestImages.Loaders(), TestImages.App(0x100), new UpdateOptions { WaitDeviceSeconds = null });
            Assert.Throws<OperationCanceledException>(() => s.Run(cts.Token));
            Assert.Equal(UpdateStage.WaitDevice, s.Stage);
            Assert.False(s.FlashTouched);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(60)]
    public void LateDevice_Updates_AndElapsedExcludesWait(int? limit)
    {
        var (dev, _, img) = Sim.Make(new UpdateOptions());
        var link = new LateLink(dev, TimeSpan.FromSeconds(2));
        var s = new UpdateSession(link, TestImages.Loaders(), img, new UpdateOptions { WaitDeviceSeconds = limit });
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = s.Run(CancellationToken.None);
        Assert.True(s.ExcludedWait.TotalSeconds >= 1.9, $"대기 {s.ExcludedWait}");
        Assert.True(r.Elapsed <= sw.Elapsed - s.ExcludedWait, $"소요 {r.Elapsed}, 전체 {sw.Elapsed}");
    }

    [Fact]
    public void NoiseInsteadOfBootEcho_SaysNotBootMode()
    {
        LoaderSet loaders = TestImages.Loaders();
        var s = new UpdateSession(new SilentLink { Reply = 0x00 }, loaders, TestImages.App(0x100), new UpdateOptions { WaitDeviceSeconds = 1 });
        var ex = Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Contains("업데이트 모드 아님", ex.Message);
        Assert.False(ex.NoResponse);     // 연속 작업에서도 '대기 종료'로 숨기지 않음
    }

    [Fact]
    public void ConverterPulledDuringErase_SaysKeepPowerOn()
    {
        // 지우기 명령에서 변환기가 빠지는 시점을 찾음 (명령 수는 이미지 · 로더에 따라 달라짐)
        for (int n = 1; n < 200; n++)
        {
            var (dev, s, _) = Sim.Make(new UpdateOptions());
            dev.UnplugAfterCommands = n;
            Exception? ex = Record.Exception(() => s.Run(CancellationToken.None));
            if (ex == null) break;
            if (s.Stage != UpdateStage.Erase || !s.FlashTouched) continue;
            var le = Assert.IsType<LinkException>(ex);
            Assert.Equal(UpdateSession.EraseHoldSeconds, le.HoldPowerSeconds);
            Assert.Contains("전원 끄지 말 것", le.Fix);
            return;
        }
        Assert.Fail("지우기 중 분리 시점을 찾지 못함");
    }

    [Fact]
    public void CheckSetup_PassesWithBuiltInLoaders()
    {
        var (_, s, _) = Sim.Make(new UpdateOptions());
        s.CheckSetup();
    }

    [Fact]
    public void LinkErrors_AreShownAsFieldText_WithRawDetail()
    {
        var (dev, s, _) = Sim.Make(new UpdateOptions());
        dev.DropResponses[Cmd.Write] = 100;     // 커널 보내는 중 응답 끊김
        var ex = Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Equal("로더 보내는 중 통신 끊김", ex.Message);
        Assert.Contains("0x02", ex.Detail);
        Assert.False(s.FlashTouched);
    }

    /// <summary>
    /// 실행 중인 AGV 앱이 케이블을 감지하고 리셋해 ROM으로 가는 장치: 그동안 앱이 보내던 데이터를 버리고 연결되어야 함.
    /// 앱 데이터에 'A'가 섞이거나 'A'로 끝나도 ROM으로 착각하지 않고, 그 사이 다른 보율의 PING을 보내지 않아야 함
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("0041")]
    [InlineData("4100F3")]
    [InlineData("F34141")]
    public void AppResetsIntoRom_Updates(string appData)
    {
        for (int polls = 1; polls <= 8; polls++)
        {
            var (dev, _, img) = Sim.Make(new UpdateOptions());
            var link = new AppLink(dev, polls, Convert.FromHexString(appData));
            new UpdateSession(link, TestImages.Loaders(), img, new UpdateOptions { TargetBaud = 460800 }).Run(CancellationToken.None);
            Assert.False(link.OtherBaudWhileApp);
            Sim.AssertFlashMatches(dev, img);
        }
    }

    /// <summary>앱의 마지막 데이터와 ROM의 echo가 한 번에 들어와도 연결</summary>
    [Fact]
    public void AppDataJustBeforeRomEcho_Updates()
    {
        var (dev, _, img) = Sim.Make(new UpdateOptions());
        var link = new AppLink(dev, 2, [0x00, 0xF3]) { TailAfterReset = true };
        new UpdateSession(link, TestImages.Loaders(), img, new UpdateOptions()).Run(CancellationToken.None);
        Sim.AssertFlashMatches(dev, img);
    }

    /// <summary>'A'를 polls번 받을 때까지는 앱 (매번 appData를 보냄), 그 뒤로는 ROM</summary>
    private sealed class AppLink(ISerialLink dev, int polls, byte[] appData) : ISerialLink
    {
        private readonly Queue<byte> _app = new();
        private int _polls;
        private bool _tailSent;
        public bool TailAfterReset { get; init; }
        public bool OtherBaudWhileApp { get; private set; }
        public int BaudRate => dev.BaudRate;
        public void SetBaud(int baud) => dev.SetBaud(baud);
        public void DiscardInput()
        {
            _app.Clear();
            dev.DiscardInput();
        }
        public void Drain() => dev.Drain();
        public void Write(ReadOnlySpan<byte> data)
        {
            if (_polls >= polls)
            {
                dev.Write(data);
                if (!TailAfterReset || _tailSent) return;
                _tailSent = true;
            }
            else
            {
                if (dev.BaudRate != 19200) OtherBaudWhileApp = true;
                if (data.Length != 1 || data[0] != 'A') return;
                _polls++;
            }
            foreach (byte b in appData) _app.Enqueue(b);
        }
        public int ReadByte(int timeoutMs) => _app.TryDequeue(out byte b) ? b : _polls >= polls ? dev.ReadByte(timeoutMs) : -1;
        public void Dispose() => dev.Dispose();
    }

    /// <summary>정한 시간 뒤에 전원이 켜지는 장치</summary>
    private sealed class LateLink(ISerialLink dev, TimeSpan delay) : ISerialLink
    {
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private bool On => _sw.Elapsed >= delay;
        public int BaudRate => dev.BaudRate;
        public void SetBaud(int baud) => dev.SetBaud(baud);
        public void DiscardInput() => dev.DiscardInput();
        public void Drain() => dev.Drain();
        public void Write(ReadOnlySpan<byte> data) { if (On) dev.Write(data); }
        public int ReadByte(int timeoutMs)
        {
            if (On) return dev.ReadByte(timeoutMs);
            Thread.Sleep(20);
            return -1;
        }
        public void Dispose() => dev.Dispose();
    }

    private sealed class SilentLink : ISerialLink
    {
        public int? Reply { get; init; }
        public int BaudRate { get; private set; } = 19200;
        public void SetBaud(int baud) => BaudRate = baud;
        public void Write(ReadOnlySpan<byte> data) { }
        public int ReadByte(int timeoutMs)
        {
            if (Reply is int r) return r;
            Thread.Sleep(Math.Min(timeoutMs, 20));
            return -1;
        }
        public void DiscardInput() { }
        public void Drain() { }
        public void Dispose() { }
    }
}

/// <summary>625,000 bps: 안 되면 460,800, 115,200 순으로 낮춤</summary>
public class Baud625Tests
{
    [Theory]
    [InlineData(1_000_000, int.MaxValue, int.MaxValue, int.MaxValue, 625000)]    // 모두 지원
    [InlineData(500_000, int.MaxValue, int.MaxValue, int.MaxValue, 460800)]      // 보드가 625,000을 못 받음
    [InlineData(1_000_000, 500_000, int.MaxValue, int.MaxValue, 460800)]         // 장치 → PC만 깨짐
    [InlineData(1_000_000, int.MaxValue, 500_000, int.MaxValue, 460800)]         // PC 포트가 625,000 미지원
    [InlineData(1_000_000, int.MaxValue, 115_200, int.MaxValue, 115200)]         // 내장 COM 포트 (상한 115,200)
    [InlineData(1_000_000, int.MaxValue, int.MaxValue, 500_000, 460800)]         // PING은 되고 긴 블록만 깨짐
    [InlineData(1_000_000, int.MaxValue, int.MaxValue, 200_000, 115200)]
    [InlineData(250_000, int.MaxValue, int.MaxValue, int.MaxValue, 115200)]      // MAX3232급 트랜시버
    public void UsesFastestWorkingBaud(int board, int toPc, int pcPort, int longFrames, int expected)
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 625000 });
        (dev.MaxBaud, dev.MaxBaudDeviceToPc, dev.PortMaxBaud, dev.MaxBaudLongFrames) = (board, toPc, pcPort, longFrames);
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.Equal(expected, r.Baud);
        Assert.Equal(expected < 625000, r.BaudFellBack);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void Default460800_OnBuiltInComPort_Uses115200()
    {
        var (dev, s, img) = Sim.Make(new UpdateOptions { TargetBaud = 460800 });
        dev.PortMaxBaud = 115200;
        Assert.Equal(115200, s.Run(CancellationToken.None).Baud);
        Sim.AssertFlashMatches(dev, img);
    }
}

/// <summary>속도 개선: 쓰는 동안 다음 블록 수신(커널 v1.2) · 1단 로더 echo 묶음 확인</summary>
public class PipelineTests
{
    private static (SimulatedDevice Dev, UpdateSession Session, FirmwareImage Image) Fast(UpdateOptions? opt = null)
    {
        var m = Sim.Make(opt ?? new UpdateOptions { TargetBaud = 460800 });
        m.Dev.ProgramUsPerWord = 50;
        return m;
    }

    [Fact]
    public void NextBlocksArriveWhileProgramming_AndTimeOverlaps()
    {
        var (dev, s, img) = Fast();
        UpdateResult r = s.Run(CancellationToken.None);
        Sim.AssertFlashMatches(dev, img);
        Assert.Equal(0, r.Retries);
        Assert.InRange(dev.MaxQueuedPrograms, 2, DeviceClient.ProgramWindow);

        var (old, s2, _) = Fast();
        old.KernelMinor = 1;
        Assert.Equal(0, s2.Run(CancellationToken.None).Retries);     // 옛 커널에는 한 블록씩만 보냄
        Assert.Equal(1, old.MaxQueuedPrograms);
        Sim.AssertFlashMatches(old, img);
        // 460800 bps에서 전송과 쓰기 시간이 비슷하므로 겹치면 쓰기 단계에서 2초 넘게 줄어야 함
        Assert.True(old.NowMs - dev.NowMs > 2000, $"옛 커널 {old.NowMs:0} ms, 새 커널 {dev.NowMs:0} ms");
    }

    [Fact]
    public void LostBlocks_AreResentIndividually()
    {
        var (dev, s, img) = Fast();
        dev.DropEveryNthProgram = 45;       // 약 100블록 중 2개
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.InRange(r.Retries, 1, 8);
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void LostResponses_DoNotProgramTwice()
    {
        var (dev, s, img) = Fast();
        dev.DropResponses[Cmd.Program] = 2;
        UpdateResult r = s.Run(CancellationToken.None);
        Assert.True(r.Retries >= 2);
        Assert.Equal(s.PlanChunks().Count + 1, dev.ProgramCount);       // + 진입점
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void FramesLostWhileProgramming_FallsBackToStepwise()
    {
        // 실보드에서 쓰는 동안 수신이 전혀 안 되더라도 업데이트는 끝나야 함
        var (dev, _, img) = Fast();
        dev.LoseFramesWhileBusy = true;
        var logs = new List<string>();
        var s = new UpdateSession(dev, TestImages.Loaders(), img, new UpdateOptions { TargetBaud = 460800 }, null, (_, m) => logs.Add(m));
        s.Run(CancellationToken.None);
        Assert.Contains(logs, m => m.Contains("한 블록씩"));
        Sim.AssertFlashMatches(dev, img);
    }

    [Fact]
    public void DeadLinkDuringProgram_GivesUp()
    {
        var (dev, s, _) = Fast();
        dev.DropResponses[Cmd.Program] = int.MaxValue;
        var ex = Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Contains("쓰는 중 통신 끊김", ex.Message);
        Assert.Equal(0xFFFF, dev.Flash[F2808.EntryPoint - F2808.FlashStart]);
    }

    [Fact]
    public void RomEchoWindow_FailsCleanly_AndStepwiseWorks()
    {
        var (dev, s, img) = Fast();
        dev.RomMaxBurst = 2;        // 묶어 보내면 뒤 바이트를 잃는 ROM
        Assert.Throws<LinkException>(() => s.Run(CancellationToken.None));
        Assert.Equal(UpdateStage.LoadStage1, s.Stage);
        Assert.False(s.FlashTouched);

        var again = Sim.Reboot(dev);
        again.RomMaxBurst = 2;
        Sim.Session(again, img, new UpdateOptions { RomEchoWindow = 1 }).Run(CancellationToken.None);
        Sim.AssertFlashMatches(again, img);
    }
}

public class CancelTests
{
    [Fact]
    public void CancelDuringProgram_LeavesNoEntryPoint()
    {
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage img = TestImages.App(0x10000);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Stage == UpdateStage.Program && p.StageFraction > 0.3) cts.Cancel(); });
        var s = new UpdateSession(dev, loaders, img, new UpdateOptions(), progress);
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(cts.Token));
        Assert.True(s.FlashTouched);
        Assert.Equal(0xFFFF, dev.Flash[F2808.EntryPoint - F2808.FlashStart]);
    }

    [Fact]
    public void CancelDuringErase_FinishesCurrentSector()
    {
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage img = TestImages.App(0x10000);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry);
        using var cts = new CancellationTokenSource();
        var progress = new SyncProgress(p => { if (p.Stage == UpdateStage.Erase && p.Message.StartsWith("섹터 D")) cts.Cancel(); });
        var s = new UpdateSession(dev, loaders, img, new UpdateOptions(), progress);
        Assert.ThrowsAny<OperationCanceledException>(() => s.Run(cts.Token));
        Assert.Equal(new[] { 'D' }, dev.ErasedSectors);     // 시작한 섹터는 끝까지, 다음 섹터는 시작하지 않음
    }

    /// <summary>Progress&lt;T&gt;는 동기화 컨텍스트로 보내므로 시험에서는 바로 부르는 것을 씀</summary>
    private sealed class SyncProgress(Action<UpdateProgress> a) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => a(value);
    }
}

public class ParserRobustnessTests
{
    [Fact]
    public void ZeroLengthExtendedAddressRecord_IsInvalidData()
    {
        Assert.Throws<InvalidDataException>(() => FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(":00000004FC\r\n:00000001FF\r\n")));
    }

    [Fact]
    public void ShortCoff_IsInvalidData()
    {
        byte[] coff = ObjectFile.BuildCoff([(".text", F2808.FlashStart, new ushort[] { 1, 2, 3 }, 0)], 0);
        for (int len = 22; len < coff.Length; len += 7)
            Assert.Throws<InvalidDataException>(() => FirmwareImage.FromBytes(coff[..len]));
    }

    [Fact]
    public void EntryPointNotLongBranch_IsWarningOnly()
    {
        var words = new SortedDictionary<uint, ushort> { [F2808.EntryPoint] = 0xFFFF, [F2808.EntryPoint + 1] = 0xFFFF };
        var issues = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(TestImages.IntelHex(words, false))).Validate();
        Assert.Contains(issues, i => !i.IsError && i.Message.Contains("LB"));
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    /// <summary>진입점이 분기 명령이 아닌 .out도 끝까지 쓰고, 플래시는 파일 그대로</summary>
    [Theory]
    [InlineData(new ushort[] { 0xFFFF, 0xFFFF })]
    [InlineData(new ushort[] { 0x1234, 0x5678 })]
    public void BadEntryPoint_StillUpdates(ushort[] entry)
    {
        FirmwareImage img = Coff((".text", F2808.FlashStart, [0x1111, 0x2222, 0x3333], 0x20), ("codestart", F2808.EntryPoint, entry, 0x20));
        Assert.DoesNotContain(img.Validate(), i => i.IsError);

        // 정상 펌웨어가 든 장치: 옛 진입점이 남지 않아야 함
        var (first, s, _) = Sim.Make(new UpdateOptions());
        s.Run(CancellationToken.None);
        var dev = Sim.Reboot(first);
        Sim.Session(dev, img, new UpdateOptions()).Run(CancellationToken.None);
        Sim.AssertFlashMatches(dev, img);
        Assert.Equal(entry[0], dev.Flash[F2808.EntryPoint - F2808.FlashStart]);
        Assert.Equal(entry[1], dev.Flash[F2808.EntryPoint + 1 - F2808.FlashStart]);
    }

    private static FirmwareImage Coff(params (string, uint, ushort[], uint)[] sections) =>
        FirmwareImage.FromBytes(ObjectFile.BuildCoff(sections, F2808.FlashStart));

    /// <summary>진입점도 섹터 A도 없는 앱: 전체 지우기나 처음부터 다시 쓰기를 골라도 다른 섹터(부트로더)는 한 워드도 바뀌지 않음</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void AppWithoutEntry_KeepsOtherSectors(bool eraseAll, bool rewriteAll)
    {
        FirmwareImage img = Coff((".text", 0x3EC000, [0x1111, 0x2222, 0x3333], 0x20));
        Assert.True(img.KeepsBootloader);
        Assert.DoesNotContain(img.Validate(), i => i.IsError);
        Assert.Contains(img.Validate(), i => i.Message.Contains("codestart"));

        var (first, s, _) = Sim.Make(new UpdateOptions());
        s.Run(CancellationToken.None);
        var dev = Sim.Reboot(first);
        UpdateSession app = Sim.Session(dev, img, new UpdateOptions { EraseAll = eraseAll, RewriteAll = rewriteAll });
        UpdateResult r = app.Run(CancellationToken.None);
        Assert.Equal(new[] { 'C' }, r.ErasedSectors);
        Assert.Equal(new[] { 'C' }, dev.ErasedSectors);
        for (uint a = F2808.FlashStart; a <= F2808.FlashEnd; a++)
        {
            ushort expected = F2808.SectorIndex(a) == 1 ? img.WordAt(a) ?? 0xFFFF : first.Flash[a - F2808.FlashStart];
            Assert.True(expected == dev.Flash[a - F2808.FlashStart], $"0x{a:X6}");
        }
    }

    /// <summary>진입점 없이(또는 한 워드만) 섹터 A를 쓰는 파일: 지우면 부트로더의 진입점이 사라지므로 막음</summary>
    [Fact]
    public void SectorAWithoutEntry_IsError()
    {
        Assert.Contains(Coff((".text", 0x3F4000, [0x1111], 0x20)).Validate(), i => i.IsError && i.Message.Contains("부트로더"));
        Assert.Contains(Coff(("codestart", F2808.EntryPoint, [0x007E], 0x20)).Validate(), i => i.IsError);
    }

    [Fact]
    public void ByteAddressedHex_WithFewOtpWords_StillDetected()
    {
        // 바이트 주소 파일에 워드 주소처럼 보이는 OTP(0x3D7800) 데이터가 조금 섞여도 플래시 쪽이 대부분이면 바이트 주소로 판별
        var sb = new StringBuilder();
        void Line(uint addr, byte type, byte[] data)
        {
            var rec = new List<byte> { (byte)data.Length, (byte)(addr >> 8), (byte)addr, type };
            rec.AddRange(data);
            byte sum = 0;
            foreach (byte b in rec) sum += b;
            rec.Add((byte)(0x100 - sum));
            sb.Append(':').Append(Convert.ToHexString(rec.ToArray())).Append("\r\n");
        }
        Line(0, 4, [0x00, 0x3D]);
        Line(0x7800, 0, [0x12, 0x34]);
        uint entryByte = F2808.EntryPoint * 2;
        Line(0, 4, [(byte)(entryByte >> 24), (byte)(entryByte >> 16)]);
        Line((ushort)entryByte, 0, [0x00, 0x7E, 0x80, 0x00, 0x00, 0x7E, 0x80, 0x00, 0x00, 0x7E, 0x80, 0x00]);
        Line(0, 1, []);
        FirmwareImage img = FirmwareImage.FromBytes(Encoding.ASCII.GetBytes(sb.ToString()));
        Assert.Equal((ushort)0x007E, img.WordAt(F2808.EntryPoint));
    }

    [Fact]
    public void Fuzz_Parsers_OnlyInvalidData()
    {
        var rnd = new Random(7);
        var seeds = new List<byte[]>
        {
            Encoding.ASCII.GetBytes(TestImages.IntelHex(new SortedDictionary<uint, ushort>
                { [F2808.FlashStart] = 1, [F2808.FlashStart + 1] = 2, [F2808.EntryPoint] = 0x007E, [F2808.EntryPoint + 1] = 0x8000 }, false)),
            ObjectFile.BuildCoff([(".text", F2808.FlashStart, Enumerable.Range(0, 64).Select(i => (ushort)i).ToArray(), 0),
                                  ("codestart", F2808.EntryPoint, new ushort[] { 0x007E, 0x8000 }, 0)], F2808.FlashStart),
            TestImages.Loaders().Kernel.ToStream(),
            Elf(),
        };
        for (int iter = 0; iter < 3000; iter++)
        {
            byte[] d = (byte[])seeds[iter % seeds.Count].Clone();
            int muts = rnd.Next(1, 6);
            for (int m = 0; m < muts; m++)
            {
                switch (rnd.Next(4))
                {
                    case 0: d[rnd.Next(d.Length)] ^= (byte)(1 << rnd.Next(8)); break;
                    case 1: d[rnd.Next(d.Length)] = (byte)rnd.Next(256); break;
                    case 2: d = d[..rnd.Next(1, d.Length)]; break;
                    case 3: Array.Copy(BitConverter.GetBytes(rnd.Next()), 0, d, rnd.Next(Math.Max(1, d.Length - 4)), Math.Min(4, d.Length)); break;
                }
            }
            try
            {
                FirmwareImage.FromBytes(d).Validate();
            }
            catch (InvalidDataException)
            {
            }
        }
    }

    /// <summary>최소 C28x EABI ELF: PT_LOAD 하나 (플래시 워드 주소)</summary>
    internal static byte[] Elf()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 1, 1, 1, 0 }); w.Write(new byte[8]);
        w.Write((ushort)2); w.Write(ObjectFile.ElfMachineC2000); w.Write(1u); w.Write(F2808.FlashStart);
        w.Write(52u); w.Write(0u); w.Write(0u); w.Write((ushort)52); w.Write((ushort)32); w.Write((ushort)1);
        w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
        w.Write(1u); w.Write(84u); w.Write(F2808.FlashStart); w.Write(F2808.FlashStart); w.Write(8u); w.Write(8u); w.Write(5u); w.Write(2u);
        w.Write((ushort)0x1111); w.Write((ushort)0x2222); w.Write((ushort)0x3333); w.Write((ushort)0x4444);
        return ms.ToArray();
    }

    [Fact]
    public void Elf_LoadsSegmentInWords()
    {
        FirmwareImage img = FirmwareImage.FromBytes(Elf());
        Assert.Equal(ImageFormat.ElfOut, img.Format);
        Assert.Equal((ushort)0x1111, img.WordAt(F2808.FlashStart));
        Assert.Equal((ushort)0x4444, img.WordAt(F2808.FlashStart + 3));
        Assert.Equal(4, img.WordCount);
    }
}

public class CsvTests
{
    [Fact]
    public void Field_QuotesAndDefusesFormulas()
    {
        Assert.Equal("a", Csv.Field("a"));
        Assert.Null(Csv.AverageSeconds([]));
        Assert.Equal(20, Csv.AverageSeconds([(10, false), (30, false)]));
        Assert.Equal(11, Csv.AverageSeconds([(10, true), (12, true), (60, false)]));     // 대기가 섞인 옛 기록은 뺌
        Assert.True(Csv.SkippedWrite("unchanged"));
        Assert.True(Csv.SkippedWrite("fallback from 460800; unchanged; 파라미터 2개 저장함"));
        Assert.False(Csv.SkippedWrite("erased AB"));
        Assert.False(Csv.SkippedWrite("rewrite, erased ABCD; 파라미터는 이미 정한 값과 같음"));
        Assert.False(Csv.SkippedWrite(""));
        Assert.Equal("파라미터 변경: DRS, WS, AT", Csv.ParamNote("fallback from 460800; erased AB; 파라미터 3개 변경: DRS 30에서 35, WS -2에서 20.5, AT OFF에서 ON"));
        Assert.Equal("파라미터 변경: DRS, WS, JSP, ACC 외 2개", Csv.ParamNote("erased AB; 파라미터 6개 저장함: DRS 35, WS 20.5, JSP 40, ACC 12 외 2개"));
        Assert.Null(Csv.ParamNote("unchanged; 파라미터는 이미 정한 값과 같음"));
        Assert.Null(Csv.ParamNote("erased AB"));
        Assert.Null(Csv.ParamNote("unchanged; params failed: 응답 없음"));
        Assert.Equal("\"a,b\"", Csv.Field("a,b"));
        Assert.Equal("'=cmd()", Csv.Field("=cmd()"));
        Assert.Equal("\"'=1,2\"", Csv.Field("=1,2"));
        Assert.Equal("'@x", Csv.TabField("@x"));
        Assert.Equal("a b", Csv.TabField("a\tb"));
        Assert.Equal(new[] { "x", "a,b", "q\"q" }, Csv.Split("x,\"a,b\",\"q\"\"q\""));
    }

    [Fact]
    public void CountFirmware_CountsSameCrcOnAllDays()
    {
        string[] lines =
        [
            "\uFEFFtime,port,file,crc32,result,seconds",
            "2026-12-20 10:00:00,COM3,\"C:\\a,b.out\",0x0000ABCD,ok,20.0",
            "2026-12-19 10:01:00,COM3,C:\\c.out,0x0000ABCD,ok,20.0",
            "2026-12-20 10:02:00,COM3,C:\\c.out,0x0000ABCD,fail,3.0",
            "2026-12-20 10:03:00,COM3,C:\\c.out,0x0000ABCD,cancel,3.0",
            "2026-12-20 10:04:00,COM3,C:\\c.out,0x0000ABCE,ok,20.0",
            "2026-12-20 10:05:00,COM3,C:\\c.out,,fail,3.0",
            "2026-12-20 10:06:00,COM3",
        ];
        Assert.Equal((2, 1), Csv.CountFirmware(lines, 0xABCD));
        Assert.Equal((1, 0), Csv.CountFirmware(lines, 0xABCE));
        Assert.Equal((0, 0), Csv.CountFirmware(lines, 0x1234));
        Assert.Equal((0, 0), Csv.CountFirmware([], 0xABCD));
    }
}

public class SelfUpdateTests
{
    private const string Repo = "Leepy0/DSP_Updater";

    [Theory]
    [InlineData("v0.10.0", "0.9.9", "release", true)]
    [InlineData("0.9.0", "0.10.0", "release", false)]
    [InlineData("0.5.0", "0.5.0", "release", false)]
    [InlineData("0.5.0", "0.5.0", "dev", true)]
    [InlineData("0.5.1-rc.1", "0.5.0", "release", true)]
    public void VersionCompare(string remote, string current, string channel, bool newer)
    {
        Assert.True(Versions.TryParse(remote, out Version r));
        Assert.True(Versions.TryParse(current, out Version c));
        Assert.Equal(newer, Versions.IsNewer(r, c, channel));
    }

    private static byte[] Manifest(string file = "DspUpdater.exe", string page = "https://github.com/Leepy0/DSP_Updater/releases/tag/v0.5.0") =>
        Encoding.UTF8.GetBytes($$"""{"version":"0.5.0","file":"{{file}}","sha256":"{{new string('a', 64)}}","size":1000,"page":"{{page}}","notes":"x"}""");

    [Fact]
    public void Manifest_RejectsPathTricks_AndForeignPage()
    {
        Assert.Throws<InvalidDataException>(() => UpdateManifest.Parse(Manifest(file: "../../other/evil.exe"), Repo));
        Assert.Throws<InvalidDataException>(() => UpdateManifest.Parse(Manifest(file: "evil.bat"), Repo));
        UpdateManifest m = UpdateManifest.Parse(Manifest(page: "file:///C:/Windows/System32/calc.exe"), Repo);
        Assert.StartsWith("https://github.com/Leepy0/DSP_Updater/", m.Page);
        Assert.Equal(new Version(0, 5, 0), m.Version);
    }

    [Theory]
    [InlineData("0.9.1", "- 필수: 나\n- 필수: 가\n- 새 기능")]   // 둘 다 건너뜀
    [InlineData("0.9.2", "- 필수: 나\n- 새 기능")]
    [InlineData("0.11.0", "- 새 기능")]                          // 이미 본 안내는 다시 보이지 않음
    [InlineData("0.12.0", "- 새 기능")]                          // 테스트 빌드 → 같은 번호의 정식 배포
    public void Manifest_NotesFor_AddsRequiredLinesOfSkippedVersions(string current, string expected)
    {
        UpdateManifest m = UpdateManifest.Parse(NotesManifest(
            """
            ,"versionNotes":"- 새 기능\n","required":[{"version":"0.11.0","text":"- 필수: 나"},{"version":"0.9.2","text":"- 필수: 가"},{"version":"?","text":"x"},3]
            """), Repo);
        Assert.Equal(expected, m.NotesFor(Version.Parse(current)));
    }

    [Fact]
    public void Manifest_NotesFor_OldManifest_UsesNotes() =>
        Assert.Equal("전체", UpdateManifest.Parse(NotesManifest(""), Repo).NotesFor(new Version(0, 9, 1)));

    [Fact]
    public void ReleaseNotes_Split_SeparatesRequiredLines()
    {
        var (required, other) = ReleaseNotes.Split("- 필수: 가\r\n- 나\n\n필수:다\n- 라 필수: 마\n");
        Assert.Equal(["가", "다"], required);
        Assert.Equal(["- 나", "- 라 필수: 마"], other);
        Assert.Empty(ReleaseNotes.Split("").Other);
    }

    private static byte[] NotesManifest(string extra) =>
        Encoding.UTF8.GetBytes($$"""{"version":"0.12.0","file":"DspUpdater.exe","sha256":"{{new string('a', 64)}}","size":1000,"notes":"전체"{{extra}}}""");

    [Fact]
    public void Signature_VerifiesOnlyExactBytes()
    {
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        string pub = key.ExportSubjectPublicKeyInfoPem();
        byte[] json = Manifest();
        byte[] sig = key.SignData(json, System.Security.Cryptography.HashAlgorithmName.SHA256,
                                  System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence);
        Assert.True(UpdateManifest.VerifySignature(json, sig, pub));
        json[20] ^= 1;
        Assert.False(UpdateManifest.VerifySignature(json, sig, pub));
        Assert.False(UpdateManifest.VerifySignature(Manifest(), [], pub));
        using var other = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        Assert.False(UpdateManifest.VerifySignature(Manifest(), sig, other.ExportSubjectPublicKeyInfoPem()));
    }

    [Fact]
    public void Swap_StageApplyRollback()
    {
        string dir = Directory.CreateTempSubdirectory("dspu-swap").FullName;
        try
        {
            string exe = Path.Combine(dir, "DspUpdater.exe"), dl = Path.Combine(dir, "download.bin");
            File.WriteAllText(exe, "old");
            File.WriteAllText(dl, "new");
            string sha = ExeSwap.HashFile(dl);
            ExeSwap.Stage(dl, exe, sha);
            Assert.Throws<InvalidDataException>(() => ExeSwap.Apply(exe, new string('0', 64)));
            Assert.Equal("old", File.ReadAllText(exe));
            ExeSwap.Apply(exe, sha);
            Assert.Equal("new", File.ReadAllText(exe));
            Assert.Equal("old", File.ReadAllText(exe + ".old"));
            Assert.False(File.Exists(exe + ".new"));
            ExeSwap.Rollback(exe);
            Assert.Equal("old", File.ReadAllText(exe));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

/// <summary>
/// 펌웨어 proto.c와 같은 기준 벡터 (tests/host/vectors.txt). tests/host/run.sh가 같은 파일을 C 코드로 확인하므로
/// 두 쪽 프레임 형식(시작 표시 · 길이 · 워드 순서 · CRC)이 어긋나면 한쪽에서 실패함
/// </summary>
public class FirmwareVectorTests
{
    private static string? Find(string rel)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, rel))) dir = Path.GetDirectoryName(dir);
        return dir == null ? null : Path.Combine(dir, rel);
    }

    public static IEnumerable<object[]> Cases()
    {
        string path = Find(Path.Combine("tests", "host", "vectors.txt")) ?? throw new FileNotFoundException("tests/host/vectors.txt");
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string[] f = line.Split('|');
            yield return [f[0], Convert.ToByte(f[1], 16), Convert.ToByte(f[2], 16), f[3], f[4], f[5]];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Frames_MatchFirmware(string name, byte cmd, byte seq, string payload, string request, string response)
    {
        string built = Convert.ToHexString(Frame.Build(cmd, seq, Convert.FromHexString(payload)));
        if (!name.EndsWith("_dropped")) Assert.Contains(built, request);

        // 장치 응답을 PC 쪽 Frame.Read로: 모두 CRC가 맞고, 마지막 응답은 같은 seq · cmd|0x80
        var link = new BytesLink(Convert.FromHexString(response));
        var frames = new List<(byte Cmd, byte Seq, byte[] Payload)>();
        while (Frame.Read(link, 50) is { } r) frames.Add(r);
        Assert.NotEmpty(frames);
        var last = frames[^1];
        if (name.EndsWith("_dropped"))
        {
            Assert.Single(frames);
            Assert.Equal(Cmd.Ping | 0x80, last.Cmd);
            return;
        }
        Assert.Equal(cmd | 0x80, last.Cmd);
        Assert.Equal(seq, last.Seq);
        Assert.Equal(Status.Ok, last.Payload[0]);
        if (cmd == Cmd.Ping)
        {
            Assert.Equal(new byte[] { 0, 2, 1, 1, 0x02, 0x03 }, last.Payload);
            Assert.Equal((ushort)0x0302, Frame.U16(last.Payload, 4));
        }
        if (name == "prog_resend_same_seq") Assert.Equal(frames[0].Payload, frames[1].Payload);   // 다시 실행하지 않고 보관한 응답
        if (name == "ping_resend_runs_again") Assert.Equal(2, frames.Count);
    }

    [Fact]
    public void Crc_MatchesFirmwareReference()
    {
        Assert.Equal(0x29B1, Crc.Crc16(Encoding.ASCII.GetBytes("123456789")));
        ushort[] big = Enumerable.Range(0, 1000).Select(i => (ushort)(i * 40503u)).ToArray();
        Assert.Equal(0xD1DF7A76u, Crc.Crc32Words(big));
    }

    /// <summary>CI가 TI 링커로 만든 실제 kernel.out(COFF)을 파서로 읽은 내용이 hex2000이 만든 kernel.bin 부트 테이블과 같아야 함</summary>
    [Fact]
    public void RealKernelOut_MatchesBootTable()
    {
        string? outPath = Find(Path.Combine("firmware", "bin", "kernel.out"));
        string? binPath = Find(Path.Combine("firmware", "bin", "kernel.bin"));
        if (outPath == null || binPath == null)
        {
            Assert.True(Environment.GetEnvironmentVariable("DSPU_REQUIRE_FIRMWARE") != "1", "firmware/bin/kernel.out 없음 (firmware 워크플로 결과 필요)");
            return;
        }
        var (sections, entry, kind) = ObjectFile.Read(File.ReadAllBytes(outPath));
        Assert.Equal("COFF", kind);
        BootTable bt = BootTable.TryRead(File.ReadAllBytes(binPath))!;
        Assert.Equal(bt.Entry, entry);
        var fromOut = new SortedDictionary<uint, ushort>();
        foreach (LoadSection s in sections)
            for (int i = 0; i < s.Words.Length; i++) fromOut[s.Address + (uint)i] = s.Words[i];
        foreach (Block b in bt.Blocks)
            for (int i = 0; i < b.Words.Length; i++)
                Assert.True(fromOut.TryGetValue(b.Address + (uint)i, out ushort w) && w == b.Words[i], $"0x{b.Address + (uint)i:X6}");
    }

    private sealed class BytesLink(byte[] data) : ISerialLink
    {
        private int _pos;
        public int BaudRate => 115200;
        public void SetBaud(int baud) { }
        public void Write(ReadOnlySpan<byte> d) { }
        public int ReadByte(int timeoutMs) => _pos < data.Length ? data[_pos++] : -1;
        public void DiscardInput() { }
        public void Drain() { }
        public void Dispose() { }
    }
}

internal static class Sim
{
    public static (SimulatedDevice Dev, UpdateSession Session, FirmwareImage Image) Make(UpdateOptions opt, int imageWords = 0x10000)
    {
        LoaderSet loaders = TestImages.Loaders();
        FirmwareImage image = TestImages.App(imageWords);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry, opt.OscMHz, opt.RomBaud);
        return (dev, new UpdateSession(dev, loaders, image, opt), image);
    }

    public static UpdateSession Session(SimulatedDevice dev, FirmwareImage img, UpdateOptions opt) =>
        new(dev, TestImages.Loaders(), img, opt);

    /// <summary>같은 플래시 내용으로 장치 전원 재투입 (ROM 부트부터)</summary>
    public static SimulatedDevice Reboot(SimulatedDevice dev)
    {
        LoaderSet loaders = TestImages.Loaders();
        var d = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry);
        Array.Copy(dev.Flash, d.Flash, dev.Flash.Length);
        return d;
    }

    public static void AssertFlashMatches(SimulatedDevice dev, FirmwareImage image)
    {
        for (uint a = F2808.FlashStart; a <= F2808.FlashEnd; a++)
        {
            ushort expected = image.WordAt(a) ?? 0xFFFF;
            Assert.True(expected == dev.Flash[a - F2808.FlashStart], $"0x{a:X6}: 기대 0x{expected:X4}, 실제 0x{dev.Flash[a - F2808.FlashStart]:X4}");
        }
    }
}
